using Charta.Cos;

namespace Charta.Reading;

/// <summary>
/// One page of an opened document with its inheritable attributes resolved (ISO 32000-2 §7.7.3.4, Table 31).
/// <see cref="CropBox"/> defaults to <see cref="MediaBox"/>; <see cref="Rotate"/> is normalised to 0, 90, 180 or 270.
/// </summary>
/// <remarks>
/// <see cref="Resources"/> may be the same instance on several pages (it is inherited from an ancestor node);
/// clone it before making page-specific edits. When neither the page nor any ancestor has a usable /Resources
/// dictionary, <see cref="Resources"/> is a new empty dictionary that is not attached to anything: entries added to it
/// are not part of the document until the caller stores it as the page's /Resources (and records the change).
/// </remarks>
internal sealed record PdfPageInfo(
    CosReference Reference,
    CosDictionary Dictionary,
    CosDictionary Resources,
    double[] MediaBox,
    double[] CropBox,
    int Rotate);
