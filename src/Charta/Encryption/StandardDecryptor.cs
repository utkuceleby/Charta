using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Charta.Cos;
using Charta.Reading;

namespace Charta.Encryption;

/// <summary>
/// The standard security handler on the read side (ISO 32000-2 §7.6.4), revisions 2 to 6. Authenticates a
/// password against /U and /O, derives the file encryption key, and decrypts strings and streams with the
/// per-object keys of §7.6.3.3 (Algorithm 1) or the single AES-256 key of revision 6 (and the deprecated
/// revision 5). Implements <see cref="IStreamEncryptor"/> with the same algorithm, so a writer that saves an
/// opened document keeps the input's security handler.
/// </summary>
/// <remarks>
/// Password encoding: revisions 2 to 4 use PDFDocEncoding (ISO 32000-2 Annex D) truncated to 32 bytes; a
/// character PDFDocEncoding cannot represent becomes <c>?</c> (0x3F). Revisions 5 and 6 use UTF-8 after
/// SASLprep (RFC 4013); full SASLprep is not implemented, Unicode NFKC normalisation stands in for it (it is
/// the normalisation step SASLprep prescribes, without the prohibited-character and bidi checks). The UTF-8
/// bytes are truncated to 127. /Perms is not verified.
/// </remarks>
[SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "ISO 32000-2 §7.6.3.3 and §7.6.4.3 mandate MD5 (and RC4) for revisions 2 to 4; reading such files requires them.")]
internal sealed class StandardDecryptor : IStreamEncryptor
{
    /// <summary>The 32-byte padding string of ISO 32000-2 §7.6.4.3.2, Algorithm 2 step (a).</summary>
    private static readonly byte[] PasswordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private static readonly byte[] AesSalt = "sAlT"u8.ToArray();

    private readonly byte[] _fileKey;
    private readonly CryptMethod _stringMethod;
    private readonly CryptMethod _streamMethod;
    private readonly Dictionary<string, CryptMethod> _cryptFilters;

    private StandardDecryptor(byte[] fileKey, Settings settings, bool isOwner)
    {
        _fileKey = fileKey;
        _stringMethod = settings.StringMethod;
        _streamMethod = settings.StreamMethod;
        _cryptFilters = settings.CryptFilters;
        Revision = settings.Revision;
        Permissions = settings.Permissions;
        EncryptMetadata = settings.EncryptMetadata;
        IsOwner = isOwner;
    }

    /// <summary>How one crypt filter transforms data (ISO 32000-2 §7.6.6, Table 25 /CFM).</summary>
    internal enum CryptMethod
    {
        /// <summary>No transformation (<c>/Identity</c>, or <c>/CFM /None</c>).</summary>
        Identity,

        /// <summary>RC4 with a per-object key (<c>/V2</c>).</summary>
        Rc4,

        /// <summary>AES-128-CBC with a per-object key (<c>/AESV2</c>).</summary>
        AesV2,

        /// <summary>AES-256-CBC with the file key (<c>/AESV3</c>).</summary>
        AesV3,
    }

    /// <summary>True when the password was the owner password.</summary>
    public bool IsOwner { get; }

    /// <summary>The /P permission flags (ISO 32000-2 Table 22), as a signed 32-bit value.</summary>
    public int Permissions { get; }

    /// <summary>The handler revision /R (2 to 6).</summary>
    public int Revision { get; }

    /// <summary>False when /EncryptMetadata is false: /Type /Metadata streams are stored in the clear.</summary>
    public bool EncryptMetadata { get; }

    /// <summary>
    /// Authenticates <paramref name="password"/> against <paramref name="encrypt"/> (whose entries must already be
    /// resolved): first as the user password, then as the owner password. Throws
    /// <see cref="PdfPasswordException"/> when neither matches and <see cref="PdfFormatException"/> for a handler
    /// other than /Standard or an unusable dictionary.
    /// </summary>
    public static StandardDecryptor Authenticate(CosDictionary encrypt, byte[] fileId0, string password)
    {
        ArgumentNullException.ThrowIfNull(encrypt);
        ArgumentNullException.ThrowIfNull(fileId0);
        ArgumentNullException.ThrowIfNull(password);

        var filter = encrypt.Get(CosName.Get("Filter")) as CosName;
        if (filter?.Value != "Standard")
        {
            throw new PdfFormatException($"security handler not supported: {filter?.Value ?? "(none)"}", 0);
        }

        var settings = ReadSettings(encrypt);
        return settings.Revision <= 4
            ? AuthenticateRc4Era(settings, fileId0, password)
            : AuthenticateAes256(settings, encrypt, password);
    }

    /// <summary>Decrypts one string (<paramref name="isStream"/> false) or stream payload of the given object.</summary>
    public byte[] DecryptData(ReadOnlySpan<byte> data, int objectNumber, int generation, bool isStream) =>
        Decrypt(isStream ? _streamMethod : _stringMethod, data, objectNumber, generation);

    /// <summary>
    /// Encrypts one string or stream payload with the method the input document uses for that kind: /StrF's
    /// for strings, /StmF's for streams. An Identity filter returns the data unchanged.
    /// </summary>
    public byte[] EncryptData(ReadOnlySpan<byte> data, int objectNumber, int generation, bool isStream)
    {
        var method = isStream ? _streamMethod : _stringMethod;
        switch (method)
        {
            case CryptMethod.Rc4:
                return Rc4.Transform(ObjectKey(objectNumber, generation, aes: false), data);
            case CryptMethod.AesV2:
                return AesEncrypt(ObjectKey(objectNumber, generation, aes: true), data);
            case CryptMethod.AesV3:
                return AesEncrypt(_fileKey, data);
            default:
                return data.ToArray();
        }
    }

    /// <summary>
    /// Decrypts every string and stream inside one indirect object, in place where the container allows it.
    /// Cross-reference streams are left untouched; so is the data of a /Type /Metadata stream when
    /// /EncryptMetadata is false. A stream whose first filter is /Crypt uses the crypt filter it names.
    /// </summary>
    public CosValue DecryptObject(CosValue value, int objectNumber, int generation, Func<CosValue, CosValue> resolve)
    {
        switch (value)
        {
            case CosString s:
                return new CosString(DecryptData(s.Bytes, objectNumber, generation, isStream: false));
            case CosArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    array[i] = DecryptObject(array[i], objectNumber, generation, resolve);
                }

                return array;
            case CosDictionary dictionary:
                DecryptEntries(dictionary, objectNumber, generation, resolve);
                return dictionary;
            case CosStream stream:
                return DecryptStream(stream, objectNumber, generation, resolve);
            default:
                return value;
        }
    }

    private CosStream DecryptStream(CosStream stream, int objectNumber, int generation, Func<CosValue, CosValue> resolve)
    {
        var type = stream.Dictionary.Get(CosNames.Type) as CosName;
        if (type?.Value == "XRef")
        {
            return stream;
        }

        DecryptEntries(stream.Dictionary, objectNumber, generation, resolve);
        if (type?.Value == "Metadata" && !EncryptMetadata)
        {
            return stream;
        }

        var method = CryptFilterOf(stream.Dictionary, resolve) ?? _streamMethod;
        var decrypted = new CosStream(Decrypt(method, stream.Data, objectNumber, generation)) { PreEncoded = true };
        foreach (var (key, entry) in stream.Dictionary.Entries)
        {
            decrypted.Dictionary[key] = entry;
        }

        return decrypted;
    }

    private void DecryptEntries(CosDictionary dictionary, int objectNumber, int generation, Func<CosValue, CosValue> resolve)
    {
        // Signing tools write a signature's /Contents unencrypted (it is filled in after the byte ranges are
        // hashed); decrypting it would garble it or, under AES, discard the whole signature dictionary.
        var isSignature = IsSignatureDictionary(dictionary);
        foreach (var (key, value) in dictionary.Entries.ToList())
        {
            if (isSignature && key.Value == "Contents")
            {
                continue;
            }

            dictionary[key] = DecryptObject(value, objectNumber, generation, resolve);
        }
    }

    /// <summary>
    /// True for a signature or document timestamp dictionary (ISO 32000-2 §12.8.1, Table 255), whose /Contents is
    /// never encrypted: /Type is /Sig or /DocTimeStamp, or (as /Type is optional for /Sig) the dictionary has a
    /// /ByteRange array and a /Contents string. The reader and the writers' copier share this test so a signature
    /// read in the clear is written in the clear.
    /// </summary>
    internal static bool IsSignatureDictionary(CosDictionary dictionary) =>
        dictionary.Get(CosNames.Type) is CosName { Value: "Sig" or "DocTimeStamp" }
        || (dictionary.Get(CosNames.ByteRange) is CosArray && dictionary.Get(CosNames.Contents) is CosString);

    /// <summary>The crypt filter named by a leading /Crypt stream filter (ISO 32000-2 §7.4.10), or null.</summary>
    private CryptMethod? CryptFilterOf(CosDictionary dictionary, Func<CosValue, CosValue> resolve)
    {
        var filter = resolve(dictionary.Get(CosNames.Filter) ?? CosNull.Instance);
        var parms = resolve(dictionary.Get(CosName.Get("DecodeParms")) ?? CosNull.Instance);
        if (filter is CosArray { Count: > 0 } filters)
        {
            filter = resolve(filters[0]);
            parms = parms is CosArray { Count: > 0 } parmsArray ? resolve(parmsArray[0]) : CosNull.Instance;
        }

        if (filter is not CosName { Value: "Crypt" })
        {
            return null;
        }

        var name = parms is CosDictionary p && resolve(p.Get(CosName.Get("Name")) ?? CosNull.Instance) is CosName n
            ? n.Value
            : "Identity";
        return MethodFor(name, _cryptFilters);
    }

    private byte[] Decrypt(CryptMethod method, ReadOnlySpan<byte> data, int objectNumber, int generation) => method switch
    {
        CryptMethod.Rc4 => Rc4.Transform(ObjectKey(objectNumber, generation, aes: false), data),
        CryptMethod.AesV2 => AesDecrypt(ObjectKey(objectNumber, generation, aes: true), data),
        CryptMethod.AesV3 => AesDecrypt(_fileKey, data),
        _ => data.ToArray(),
    };

    /// <summary>ISO 32000-2 §7.6.3.3 Algorithm 1: the per-object key (with <c>sAlT</c> for AESV2).</summary>
    private byte[] ObjectKey(int objectNumber, int generation, bool aes)
    {
        var n = _fileKey.Length;
        var input = new byte[n + 5 + (aes ? AesSalt.Length : 0)];
        _fileKey.CopyTo(input, 0);
        input[n] = (byte)objectNumber;
        input[n + 1] = (byte)(objectNumber >> 8);
        input[n + 2] = (byte)(objectNumber >> 16);
        input[n + 3] = (byte)generation;
        input[n + 4] = (byte)(generation >> 8);
        if (aes)
        {
            AesSalt.CopyTo(input, n + 5);
        }

        return MD5.HashData(input)[..Math.Min(n + 5, 16)];
    }

    /// <summary>AES-CBC with a 16-byte IV prefix and PKCS#5 padding (ISO 32000-2 §7.6.3.2).</summary>
    private static byte[] AesDecrypt(byte[] key, ReadOnlySpan<byte> data)
    {
        // An empty value, or a bare IV, carries no ciphertext; some writers emit these for empty strings.
        if (data.Length is 0 or 16)
        {
            return [];
        }

        if (data.Length < 32 || data.Length % 16 != 0)
        {
            throw new PdfFormatException($"AES ciphertext of {data.Length} bytes is not an IV plus whole blocks", 0);
        }

        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return aes.DecryptCbc(data[16..], data[..16], PaddingMode.PKCS7);
        }
        catch (CryptographicException e)
        {
            throw new PdfFormatException($"AES ciphertext has invalid padding: {e.Message}", 0);
        }
    }

    private static byte[] AesEncrypt(byte[] key, ReadOnlySpan<byte> data)
    {
        Span<byte> iv = stackalloc byte[16];
        RandomNumberGenerator.Fill(iv);
        using var aes = Aes.Create();
        aes.Key = key;
        var cipher = aes.EncryptCbc(data, iv, PaddingMode.PKCS7);
        var result = new byte[16 + cipher.Length];
        iv.CopyTo(result);
        cipher.CopyTo(result.AsSpan(16));
        return result;
    }

    // ---- Revisions 2 to 4 ----

    private static StandardDecryptor AuthenticateRc4Era(Settings settings, byte[] fileId0, string password)
    {
        if (settings.O.Length < 32 || settings.U.Length < 32)
        {
            throw new PdfFormatException("/O or /U is shorter than 32 bytes", 0);
        }

        var n = settings.KeyLength;
        var candidate = PdfDocEncode(password);

        // As the user password (Algorithm 6). The owner check then decides IsOwner, so a password that is both
        // the user and the owner password still counts as the owner.
        var key = FileKeyR2To4(candidate, settings, fileId0, n);
        if (UserKeyMatches(key, settings, fileId0))
        {
            var asOwner = FileKeyR2To4(RecoverUserPassword(candidate, settings, n), settings, fileId0, n);
            return new StandardDecryptor(key, settings, UserKeyMatches(asOwner, settings, fileId0));
        }

        // As the owner password (Algorithm 7): recover the user password from /O, then authenticate it.
        key = FileKeyR2To4(RecoverUserPassword(candidate, settings, n), settings, fileId0, n);
        if (UserKeyMatches(key, settings, fileId0))
        {
            return new StandardDecryptor(key, settings, isOwner: true);
        }

        throw new PdfPasswordException("The password does not match the document's user or owner password");
    }

    /// <summary>ISO 32000-2 §7.6.4.3.2 Algorithm 2: the file encryption key from a (padded) user password.</summary>
    private static byte[] FileKeyR2To4(byte[] password, Settings settings, byte[] fileId0, int n)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(Pad(password));
        md5.AppendData(settings.O.AsSpan(0, 32));
        Span<byte> p = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(p, settings.Permissions);
        md5.AppendData(p);
        md5.AppendData(fileId0);
        if (settings.Revision >= 4 && !settings.EncryptMetadata)
        {
            md5.AppendData([0xFF, 0xFF, 0xFF, 0xFF]);
        }

        var hash = md5.GetHashAndReset();
        if (settings.Revision >= 3)
        {
            for (var i = 0; i < 50; i++)
            {
                hash = MD5.HashData(hash.AsSpan(0, n));
            }
        }

        return hash[..n];
    }

    /// <summary>Algorithms 4 (R2) and 5 (R3, R4): recompute /U from a key and compare.</summary>
    private static bool UserKeyMatches(byte[] key, Settings settings, byte[] fileId0)
    {
        if (settings.Revision == 2)
        {
            return Rc4.Transform(key, PasswordPadding).AsSpan().SequenceEqual(settings.U.AsSpan(0, 32));
        }

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(PasswordPadding);
        md5.AppendData(fileId0);
        var value = Rc4.Transform(key, md5.GetHashAndReset());
        var roundKey = new byte[key.Length];
        for (var i = 1; i <= 19; i++)
        {
            XorKey(key, (byte)i, roundKey);
            value = Rc4.Transform(roundKey, value);
        }

        return value.AsSpan().SequenceEqual(settings.U.AsSpan(0, 16));
    }

    /// <summary>
    /// Algorithm 7 using Algorithm 3 steps (a) to (d): decrypt /O with a key derived from the owner password,
    /// giving the padded user password.
    /// </summary>
    private static byte[] RecoverUserPassword(byte[] ownerPassword, Settings settings, int n)
    {
        var hash = MD5.HashData(Pad(ownerPassword));
        if (settings.Revision >= 3)
        {
            for (var i = 0; i < 50; i++)
            {
                hash = MD5.HashData(hash);
            }
        }

        var key = hash[..n];
        var value = settings.O[..32];
        if (settings.Revision == 2)
        {
            return Rc4.Transform(key, value);
        }

        var roundKey = new byte[n];
        for (var i = 19; i >= 0; i--)
        {
            XorKey(key, (byte)i, roundKey);
            value = Rc4.Transform(roundKey, value);
        }

        return value;
    }

    private static void XorKey(byte[] key, byte x, byte[] destination)
    {
        for (var j = 0; j < key.Length; j++)
        {
            destination[j] = (byte)(key[j] ^ x);
        }
    }

    /// <summary>Algorithm 2 step (a): the first 32 password bytes, completed with the padding string.</summary>
    private static byte[] Pad(byte[] password)
    {
        var padded = new byte[32];
        var length = Math.Min(password.Length, 32);
        password.AsSpan(0, length).CopyTo(padded);
        PasswordPadding.AsSpan(0, 32 - length).CopyTo(padded.AsSpan(length));
        return padded;
    }

    /// <summary>PDFDocEncoding (ISO 32000-2 Annex D) of a password, truncated to 32 bytes; unmappable characters become '?'.</summary>
    private static byte[] PdfDocEncode(string password)
    {
        var bytes = new byte[Math.Min(password.Length, 32)];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = PdfDocByte(password[i]);
        }

        return bytes;
    }

    private static byte PdfDocByte(char c)
    {
        if (c is <= '\u0017' or (>= ' ' and <= '~') or (>= '\u00A1' and <= '\u00FF' and not '\u00AD'))
        {
            return (byte)c;
        }

        var index = PdfDocHigh.IndexOf(c, StringComparison.Ordinal);
        if (index >= 0)
        {
            return (byte)(0x80 + index);
        }

        index = PdfDocLow.IndexOf(c, StringComparison.Ordinal);
        return index >= 0 ? (byte)(0x18 + index) : (byte)'?';
    }

    /// <summary>PDFDocEncoding 0x80 to 0xA0 (0x9F is undefined; a NUL stands in so it never matches a password character).</summary>
    private const string PdfDocHigh =
        "\u2022\u2020\u2021\u2026\u2014\u2013\u0192\u2044\u2039\u203A\u2212\u2030\u201E\u201C\u201D\u2018"
        + "\u2019\u201A\u2122\uFB01\uFB02\u0141\u0152\u0160\u0178\u017D\u0131\u0142\u0153\u0161\u017E\u0000\u20AC";

    /// <summary>PDFDocEncoding 0x18 to 0x1F (spacing diacritics).</summary>
    private const string PdfDocLow = "\u02D8\u02C7\u02C6\u02D9\u02DD\u02DB\u02DA\u02DC";

    // ---- Revisions 5 and 6 ----

    private static StandardDecryptor AuthenticateAes256(Settings settings, CosDictionary encrypt, string password)
    {
        var ue = StringBytes(encrypt, "UE");
        var oe = StringBytes(encrypt, "OE");
        if (settings.O.Length < 48 || settings.U.Length < 48 || ue.Length < 32 || oe.Length < 32)
        {
            throw new PdfFormatException("/O, /U, /OE or /UE is too short for a revision 5 or 6 handler", 0);
        }

        var candidate = Utf8Password(password);
        var u48 = settings.U[..48];
        var o = settings.O;

        // Algorithm 2.A: validation hashes cover the password and the validation salt (bytes 32 to 39);
        // owner hashes also cover the 48-byte /U.
        var isUser = Hash(settings.Revision, candidate, settings.U[32..40], []).AsSpan().SequenceEqual(settings.U.AsSpan(0, 32));
        var isOwner = Hash(settings.Revision, candidate, o[32..40], u48).AsSpan().SequenceEqual(o.AsSpan(0, 32));
        if (!isUser && !isOwner)
        {
            throw new PdfPasswordException("The password does not match the document's user or owner password");
        }

        // The key salt (bytes 40 to 47) gives the intermediate key that unwraps /UE or /OE.
        var intermediate = isUser
            ? Hash(settings.Revision, candidate, settings.U[40..48], [])
            : Hash(settings.Revision, candidate, o[40..48], u48);
        var fileKey = AesUnwrap(intermediate, isUser ? ue[..32] : oe[..32]);
        return new StandardDecryptor(fileKey, settings, isOwner);
    }

    /// <summary>Revision 6 uses Algorithm 2.B; revision 5 (deprecated) uses a single SHA-256.</summary>
    private static byte[] Hash(int revision, byte[] password, byte[] salt, byte[] udata) =>
        revision >= 6
            ? StandardSecurityHandler.Hash2B(password, salt, udata)
            : SHA256.HashData([.. password, .. salt, .. udata]);

    private static byte[] AesUnwrap(byte[] key, byte[] wrapped)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(wrapped, new byte[16], PaddingMode.None);
    }

    private static byte[] Utf8Password(string password)
    {
        string normalized;
        try
        {
            normalized = password.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // Not valid UTF-16 (a lone surrogate): it cannot be normalised, so use it as given. UTF-8 encoding turns
            // the bad code unit into U+FFFD, and a wrong password then surfaces as PdfPasswordException only.
            normalized = password;
        }

        var bytes = Encoding.UTF8.GetBytes(normalized);
        return bytes.Length <= 127 ? bytes : bytes[..127];
    }

    // ---- /Encrypt dictionary ----

    private static Settings ReadSettings(CosDictionary encrypt)
    {
        var v = Integer(encrypt, "V") ?? 0;
        var r = Integer(encrypt, "R") ?? 0;
        if (v is < 1 or > 5 || r is < 2 or > 6)
        {
            throw new PdfFormatException($"Standard security handler /V {v} /R {r} is not supported", 0);
        }

        // /P is a 32-bit field; some writers store it unsigned. Keep the low 32 bits either way.
        var permissions = unchecked((int)(Integer(encrypt, "P") ?? 0));
        var encryptMetadata = encrypt.Get(CosName.Get("EncryptMetadata")) is not CosBoolean { Value: false };

        var filters = new Dictionary<string, CryptMethod>(StringComparer.Ordinal);
        CryptMethod stringMethod, streamMethod;
        if (v >= 4)
        {
            if (encrypt.Get(CosName.Get("CF")) is CosDictionary cf)
            {
                foreach (var (name, entry) in cf.Entries)
                {
                    filters[name.Value] = entry is CosDictionary definition ? MethodOf(definition) : CryptMethod.Identity;
                }
            }

            stringMethod = MethodFor((encrypt.Get(CosName.Get("StrF")) as CosName)?.Value ?? "Identity", filters);
            streamMethod = MethodFor((encrypt.Get(CosName.Get("StmF")) as CosName)?.Value ?? "Identity", filters);
        }
        else
        {
            stringMethod = streamMethod = CryptMethod.Rc4;
        }

        return new Settings(
            (int)r, permissions, encryptMetadata, StringBytes(encrypt, "O"), StringBytes(encrypt, "U"),
            KeyLength(encrypt, (int)r, stringMethod, streamMethod), stringMethod, streamMethod, filters);
    }

    /// <summary>
    /// The file key length n in bytes for revisions 2 to 4: 5 for R2; otherwise /Length bits (or, for V4 without
    /// /Length, the stream crypt filter's /Length, which writers give in bytes or bits), within 40 to 128.
    /// AESV2 always uses a 128-bit key. Revisions 5 and 6 use 32 bytes (the key comes from /UE or /OE).
    /// </summary>
    private static int KeyLength(CosDictionary encrypt, int revision, CryptMethod stringMethod, CryptMethod streamMethod)
    {
        if (revision == 2)
        {
            return 5;
        }

        if (revision >= 5)
        {
            return 32;
        }

        if (stringMethod == CryptMethod.AesV2 || streamMethod == CryptMethod.AesV2)
        {
            return 16;
        }

        var bits = Integer(encrypt, "Length");
        if (bits is null && encrypt.Get(CosName.Get("CF")) is CosDictionary cf
            && encrypt.Get(CosName.Get("StmF")) is CosName stmF && cf.Get(stmF) is CosDictionary definition)
        {
            bits = Integer(definition, "Length");
            if (bits < 40)
            {
                bits *= 8;
            }
        }

        return (int)Math.Clamp(bits ?? 40, 40, 128) / 8;
    }

    private static CryptMethod MethodOf(CosDictionary definition) =>
        (definition.Get(CosName.Get("CFM")) as CosName)?.Value switch
        {
            null or "None" => CryptMethod.Identity,
            "V2" => CryptMethod.Rc4,
            "AESV2" => CryptMethod.AesV2,
            "AESV3" => CryptMethod.AesV3,
            var other => throw new PdfFormatException($"Crypt filter method /{other} is not supported", 0),
        };

    private static CryptMethod MethodFor(string name, Dictionary<string, CryptMethod> filters)
    {
        if (name == "Identity")
        {
            return CryptMethod.Identity;
        }

        return filters.TryGetValue(name, out var method)
            ? method
            : throw new PdfFormatException($"Crypt filter /{name} is not defined in /CF", 0);
    }

    private static long? Integer(CosDictionary dictionary, string key) =>
        dictionary.Get(CosName.Get(key)) is CosInteger i ? i.Value : null;

    private static byte[] StringBytes(CosDictionary dictionary, string key) =>
        dictionary.Get(CosName.Get(key)) is CosString s ? s.Bytes : [];

    private sealed record Settings(
        int Revision,
        int Permissions,
        bool EncryptMetadata,
        byte[] O,
        byte[] U,
        int KeyLength,
        CryptMethod StringMethod,
        CryptMethod StreamMethod,
        Dictionary<string, CryptMethod> CryptFilters);
}
