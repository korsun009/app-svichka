using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

internal sealed record CodexCompatibilityEntry(string Version, bool Verified, int RecoveryGraceSeconds,
    string? VerifiedOn, string? Verification);

internal sealed record CodexCompatibilityCatalog(int Revision, IReadOnlyList<CodexCompatibilityEntry> Versions)
{
    internal const int MaximumBytes = 64 * 1024;
    private static readonly Version LegacyRecoveryBoundary = new(26, 1111, 2228, 0);
    private static readonly Lazy<CodexCompatibilityCatalog> Seed = new(LoadBundled);

    internal static CodexCompatibilityCatalog Bundled => Seed.Value;

    internal static bool TryParsePackageVersion(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) &&
            parsed.Major <= ushort.MaxValue && parsed.Minor <= ushort.MaxValue &&
            parsed.Build is >= 0 and <= ushort.MaxValue && parsed.Revision is >= 0 and <= ushort.MaxValue &&
            parsed.ToString() == value)
        {
            version = parsed;
            return true;
        }

        version = null!;
        return false;
    }

    internal static int DefaultRecoveryGraceSeconds(string? version) =>
        TryParsePackageVersion(version, out var parsed) && parsed <= LegacyRecoveryBoundary ? 2 : 30;

    internal static CodexCompatibilityCatalog Parse(string json)
    {
        if (json.Length > MaximumBytes || Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw InvalidCatalog();

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = ReadFields(document.RootElement, "schemaVersion", "revision", "versions");
        if (!ReadInteger(root, "schemaVersion", out var schema) || schema != 1 ||
            !ReadInteger(root, "revision", out var revision) || revision < 1 ||
            !root.TryGetValue("versions", out var versions) || versions.ValueKind != JsonValueKind.Array ||
            versions.GetArrayLength() is < 1 or > 512)
            throw InvalidCatalog();

        var entries = new List<CodexCompatibilityEntry>(versions.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in versions.EnumerateArray())
        {
            var fields = ReadFields(entry, "version", "verified", "recoveryGraceSeconds", "verifiedOn", "verification");
            var version = ReadString(fields, "version");
            if (version is null || !TryParsePackageVersion(version, out _) || !seen.Add(version) ||
                !fields.TryGetValue("verified", out var verifiedValue) ||
                verifiedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !ReadInteger(fields, "recoveryGraceSeconds", out var grace) || grace is not (2 or 30))
                throw InvalidCatalog();

            var verified = verifiedValue.GetBoolean();
            var verifiedOn = ReadString(fields, "verifiedOn");
            var verification = ReadString(fields, "verification");
            if (verified || fields.ContainsKey("verifiedOn") || fields.ContainsKey("verification"))
            {
                if (!DateOnly.TryParseExact(verifiedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _) || !IsRepositoryEvidencePath(verification))
                    throw InvalidCatalog();
            }

            entries.Add(new CodexCompatibilityEntry(version, verified, grace, verifiedOn, verification));
        }
        return new CodexCompatibilityCatalog(revision, entries);
    }

    private static CodexCompatibilityCatalog LoadBundled()
    {
        using var stream = typeof(CodexCompatibilityCatalog).Assembly.GetManifestResourceStream("codex-compatibility.json")
            ?? throw new InvalidOperationException("The bundled Codex compatibility catalog is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    private static Dictionary<string, JsonElement> ReadFields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw InvalidCatalog();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !fields.TryAdd(property.Name, property.Value))
                throw InvalidCatalog();
        return fields;
    }

    private static bool ReadInteger(IReadOnlyDictionary<string, JsonElement> fields, string name, out int value)
    {
        value = default;
        return fields.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out value);
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool IsRepositoryEvidencePath(string? path) =>
        path is { Length: <= 256 } && path.StartsWith("docs/", StringComparison.Ordinal) &&
        path.EndsWith(".md", StringComparison.Ordinal) &&
        path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    private static InvalidDataException InvalidCatalog() => new("Invalid Codex compatibility catalog.");
}
