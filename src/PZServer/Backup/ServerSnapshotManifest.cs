using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

/// <summary>
/// Versioned manifest stored inside each published snapshot archive.
/// </summary>
public sealed class ServerSnapshotManifest
{
    public const int CurrentFormatVersion = 1;
    public const int MaxEntries = 250000;
    public const long MaxTotalBytes = 32L * 1024L * 1024L * 1024L;
    public const int MaxRelativePathLength = 240;
    public const int MaxManifestUtf8Bytes = 1024 * 1024;

    [JsonProperty("formatVersion")]
    public int FormatVersion { get; set; }

    [JsonProperty("snapshotId")]
    public string SnapshotId { get; set; }

    [JsonProperty("timestampUtc")]
    public string TimestampUtc { get; set; }

    [JsonProperty("logicalRoots")]
    public List<string> LogicalRoots { get; set; } = new List<string>();

    [JsonProperty("entries")]
    public List<ServerSnapshotManifestEntry> Entries { get; set; } = new List<ServerSnapshotManifestEntry>();

    [JsonProperty("totalBytes")]
    public long TotalBytes { get; set; }

    [JsonProperty("totalEntries")]
    public int TotalEntries { get; set; }

    /// <summary>
    /// Serializes the manifest to stable JSON for inclusion in the archive.
    /// </summary>
    public string ToJson()
    {
        return JsonConvert.SerializeObject(this, Formatting.Indented);
    }

    /// <summary>
    /// Parses and validates structural manifest requirements without trusting archive contents blindly.
    /// </summary>
    public static bool TryParse(string json, out ServerSnapshotManifest manifest, out string error)
    {
        manifest = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Manifest is empty.";
            return false;
        }

        try
        {
            JsonLoadSettings loadSettings = new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                CommentHandling = CommentHandling.Ignore,
                LineInfoHandling = LineInfoHandling.Ignore
            };
            JObject document;
            using (StringReader stringReader = new StringReader(json))
            using (JsonTextReader jsonReader = new JsonTextReader(stringReader)
            {
                DateParseHandling = DateParseHandling.None
            })
            {
                document = JObject.Load(jsonReader, loadSettings);
            }

            if (!TryReadCanonicalTimestampToken(document, out string timestampUtcValue, out error))
                return false;

            JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                DateParseHandling = DateParseHandling.None
            });
            manifest = document.ToObject<ServerSnapshotManifest>(serializer);
            if (manifest != null)
                manifest.TimestampUtc = timestampUtcValue;
        }
        catch (Exception ex)
        {
            error = "Manifest JSON is malformed: " + ex.GetType().Name;
            return false;
        }

        if (manifest == null)
        {
            error = "Manifest deserialized to null.";
            return false;
        }

        if (manifest.FormatVersion != CurrentFormatVersion)
        {
            error = "Unsupported manifest format version.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.SnapshotId))
        {
            error = "Manifest snapshotId is required.";
            return false;
        }

        if (!ServerSnapshotIdentityRules.TryParseManifestTimestampUtc(manifest.TimestampUtc, out _))
        {
            error = "Manifest timestampUtc must use the canonical UTC format.";
            return false;
        }

        if (!HasExactRequiredLogicalRoots(manifest.LogicalRoots, out error))
            return false;

        if (manifest.Entries == null)
        {
            error = "Manifest entries are required.";
            return false;
        }

        if (manifest.Entries.Count > MaxEntries)
        {
            error = "Manifest entry count exceeds supported limits.";
            return false;
        }

        if (manifest.TotalBytes < 0 || manifest.TotalBytes > MaxTotalBytes)
        {
            error = "Manifest totalBytes exceeds supported limits.";
            return false;
        }

        return true;
    }

    private static bool TryReadCanonicalTimestampToken(JObject document, out string timestampUtcValue, out string error)
    {
        timestampUtcValue = null;
        error = null;
        JToken timestampToken = document["timestampUtc"];
        if (timestampToken == null)
        {
            error = "Manifest timestampUtc must use the canonical UTC format.";
            return false;
        }

        if (timestampToken.Type != JTokenType.String)
        {
            error = "Manifest timestampUtc must use the canonical UTC format.";
            return false;
        }

        timestampUtcValue = timestampToken.Value<string>();

        if (!ServerSnapshotIdentityRules.TryParseManifestTimestampUtc(timestampUtcValue, out _))
        {
            error = "Manifest timestampUtc must use the canonical UTC format.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates that logical roots contain exactly the canonical required set once each.
    /// </summary>
    public static bool HasExactRequiredLogicalRoots(IList<string> logicalRoots, out string error)
    {
        error = null;
        if (logicalRoots == null || logicalRoots.Count != ServerSnapshotLogicalRoots.RequiredRoots.Count)
        {
            error = "Manifest logicalRoots must contain exactly the four required roots.";
            return false;
        }

        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string logicalRoot in logicalRoots)
        {
            if (string.IsNullOrWhiteSpace(logicalRoot)
                || !ServerSnapshotLogicalRoots.TryGetCanonicalRoot(logicalRoot, out string canonical))
            {
                error = "Manifest logicalRoots contain an invalid root.";
                return false;
            }

            if (!seen.Add(canonical))
            {
                error = "Manifest logicalRoots contain duplicates.";
                return false;
            }
        }

        foreach (string requiredRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            if (!seen.Contains(requiredRoot))
            {
                error = "Manifest is missing one or more required logical roots.";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses a UTC ISO-8601 timestamp from manifest metadata using the strict creator contract.
    /// </summary>
    public static bool TryParseTimestampUtc(string value, out DateTime timestampUtc)
    {
        return ServerSnapshotIdentityRules.TryParseManifestTimestampUtc(value, out timestampUtc);
    }
}

/// <summary>
/// One manifest inventory entry with relative path, size and checksum metadata.
/// </summary>
public sealed class ServerSnapshotManifestEntry
{
    [JsonProperty("relativePath")]
    public string RelativePath { get; set; }

    [JsonProperty("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonProperty("sha256")]
    public string Sha256 { get; set; }

    /// <summary>
    /// Formats a checksum for manifest output.
    /// </summary>
    public static string FormatSha256(byte[] hash)
    {
        if (hash == null || hash.Length == 0)
            return string.Empty;

        char[] chars = new char[hash.Length * 2];
        for (int i = 0; i < hash.Length; i++)
        {
            byte value = hash[i];
            chars[i * 2] = GetHexNibble(value >> 4);
            chars[i * 2 + 1] = GetHexNibble(value & 0xF);
        }

        return new string(chars);
    }

    private static char GetHexNibble(int value)
    {
        return (char)(value < 10 ? '0' + value : 'a' + (value - 10));
    }

    /// <summary>
    /// Parses a lowercase hex SHA-256 string when valid.
    /// </summary>
    public static bool TryParseSha256(string value, out byte[] hash)
    {
        hash = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64)
            return false;

        byte[] parsed = new byte[32];
        for (int i = 0; i < parsed.Length; i++)
        {
            if (!byte.TryParse(
                    value.Substring(i * 2, 2),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out parsed[i]))
            {
                return false;
            }
        }

        hash = parsed;
        return true;
    }
}
