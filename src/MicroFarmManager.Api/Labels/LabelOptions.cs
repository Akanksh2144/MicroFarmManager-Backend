namespace MicroFarmManager.Api.Labels;

public enum LabelKind
{
    Tray,
    Pack,
}

/// <summary>
/// How one kind of label looks: what it shows, how big it is, and which detail lines it carries.
/// <see cref="CopiesMatchCount"/> starts each print at one label per tray (or per unit on hand) instead of one.
/// </summary>
public sealed record LabelLayout(string Content, string Size, IReadOnlyList<string> Fields, bool CopiesMatchCount = true);

/// <summary>A farm's label defaults. <see cref="OnePerPage"/> is for label printers fed from a roll.</summary>
public sealed record LabelSettings(LabelLayout Tray, LabelLayout Pack, bool OnePerPage);

public sealed record LabelLayoutInput(string? Content, string? Size, IReadOnlyList<string>? Fields, bool? CopiesMatchCount = null);

public sealed record LabelSettingsInput(LabelLayoutInput? Tray, LabelLayoutInput? Pack, bool? OnePerPage);

/// <summary>
/// The small, fixed set of label choices. Anything outside it is rejected on
/// save and quietly replaced by the default on read, so a label always prints.
/// </summary>
public static class LabelOptions
{
    public static readonly string[] Contents = ["qr_text", "qr", "text"];

    /// <summary>Label sizes in inches (width, height), landscape.</summary>
    public static readonly IReadOnlyDictionary<string, (double Width, double Height)> Sizes =
        new Dictionary<string, (double, double)>
        {
            ["small"] = (2, 1),
            ["medium"] = (3, 2),
            ["large"] = (4, 3),
        };

    /// <summary>Detail lines in the order they print. The crop or product name always prints.</summary>
    public static readonly string[] TrayFields = ["batch", "trays", "sow", "harvest", "customer", "density", "seed_lot", "location"];

    public static readonly string[] PackFields = ["weight", "lot", "packed", "best_by", "harvest_lot", "farm"];

    public static readonly LabelSettings Defaults = new(
        new LabelLayout("qr_text", "medium", ["batch", "trays", "sow", "harvest", "customer"]),
        new LabelLayout("qr_text", "medium", ["weight", "lot", "packed", "best_by", "farm"]),
        OnePerPage: true);

    public static string[] FieldsFor(LabelKind kind) => kind == LabelKind.Tray ? TrayFields : PackFields;

    public static LabelLayout DefaultFor(LabelKind kind) => kind == LabelKind.Tray ? Defaults.Tray : Defaults.Pack;

    public static LabelLayout For(LabelSettings settings, LabelKind kind) => kind == LabelKind.Tray ? settings.Tray : settings.Pack;

    public static bool TryParseKind(string? value, out LabelKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "tray":
                kind = LabelKind.Tray;
                return true;
            case "pack":
                kind = LabelKind.Pack;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>Applies <paramref name="input"/> over <paramref name="fallback"/>; returns the first invalid choice as an error.</summary>
    public static (LabelLayout Layout, string? Error) Apply(LabelKind kind, LabelLayoutInput? input, LabelLayout fallback)
    {
        if (input is null)
        {
            return (fallback, null);
        }

        var content = input.Content?.Trim().ToLowerInvariant() ?? fallback.Content;
        if (!Contents.Contains(content))
        {
            return (fallback, $"Content must be one of: {string.Join(", ", Contents)}.");
        }

        var size = input.Size?.Trim().ToLowerInvariant() ?? fallback.Size;
        if (!Sizes.ContainsKey(size))
        {
            return (fallback, $"Size must be one of: {string.Join(", ", Sizes.Keys)}.");
        }

        var allowed = FieldsFor(kind);
        var fields = fallback.Fields;
        if (input.Fields is { } requested)
        {
            var unknown = requested.FirstOrDefault(field => !allowed.Contains(field?.Trim().ToLowerInvariant()));
            if (unknown is not null)
            {
                return (fallback, $"Unknown field '{unknown}'. Expected any of: {string.Join(", ", allowed)}.");
            }

            var picked = requested.Select(field => field.Trim().ToLowerInvariant()).ToHashSet();
            fields = allowed.Where(picked.Contains).ToList();
        }

        return (new LabelLayout(content, size, fields, input.CopiesMatchCount ?? fallback.CopiesMatchCount), null);
    }

    /// <summary>Stored settings with every invalid or missing choice replaced by its default.</summary>
    public static LabelSettings Sanitize(LabelSettingsInput? stored)
    {
        if (stored is null)
        {
            return Defaults;
        }

        var tray = Apply(LabelKind.Tray, stored.Tray, Defaults.Tray);
        var pack = Apply(LabelKind.Pack, stored.Pack, Defaults.Pack);
        return new LabelSettings(
            tray.Error is null ? tray.Layout : Defaults.Tray,
            pack.Error is null ? pack.Layout : Defaults.Pack,
            stored.OnePerPage ?? Defaults.OnePerPage);
    }
}
