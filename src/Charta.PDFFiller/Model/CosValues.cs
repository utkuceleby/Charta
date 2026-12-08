using Charta.Cos;

namespace Charta.PDFFiller.Model;

/// <summary>Small typed reads over resolved COS values.</summary>
internal static class CosValues
{
    internal static double? AsNumber(CosValue? value) => value switch
    {
        CosInteger i => i.Value,
        CosReal r => r.Value,
        _ => null,
    };

    internal static int? AsInt(CosValue? value) => AsNumber(value) is { } n && n >= int.MinValue && n <= int.MaxValue ? (int)n : null;
}
