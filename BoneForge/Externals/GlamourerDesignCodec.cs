using System.IO.Compression;
using System.Text;
using Newtonsoft.Json.Linq;

namespace BoneForge.Externals;

public static class GlamourerDesignCodec
{
    public static bool TryDecodeGlamourerDesign(string rawInput, out JObject? designObj, out string status)
    {
        designObj = null;
        var trimmed = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            status = "Paste a Glamourer Base64 share string or raw design JSON.";
            return false;
        }

        try
        {
            if (trimmed.StartsWith('{'))
            {
                designObj = JObject.Parse(trimmed);
                status = SummarizeDecodedDesign(designObj, "JSON");
                return true;
            }

            var rawBytes = Convert.FromBase64String(trimmed);
            if (rawBytes.Length == 0)
            {
                status = "Base64 design payload is empty.";
                return false;
            }

            if (rawBytes[0] == (byte)'{')
            {
                designObj = JObject.Parse(Encoding.UTF8.GetString(rawBytes));
                status = SummarizeDecodedDesign(designObj, "Base64 JSON");
                return true;
            }

            var gzipOffset = -1;
            if (rawBytes.Length >= 2 && rawBytes[0] == 0x1F && rawBytes[1] == 0x8B)
                gzipOffset = 0;
            else if (rawBytes.Length >= 3 && rawBytes[1] == 0x1F && rawBytes[2] == 0x8B)
                gzipOffset = 1;

            if (gzipOffset >= 0)
            {
                using var ms = new MemoryStream(rawBytes, gzipOffset, rawBytes.Length - gzipOffset);
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var reader = new StreamReader(gz, Encoding.UTF8);
                var json = reader.ReadToEnd();
                designObj = JObject.Parse(json);
                var verLabel = gzipOffset == 1 ? $"Base64 v{rawBytes[0]}" : "Base64 GZip";
                status = SummarizeDecodedDesign(designObj, verLabel);
                return true;
            }

            status = "Unrecognized Glamourer design format (expected JSON or Glamourer Base64 string).";
            return false;
        }
        catch (Exception ex)
        {
            designObj = null;
            status = $"Design parse failed: {ex.Message}";
            return false;
        }
    }

    public static string SummarizeDecodedDesign(JObject obj, string formatLabel)
    {
        var name = obj["Name"]?.ToString();
        var hasEquip = obj["Equipment"] is JObject eq && eq.Count > 0;
        var hasCust = obj["Customize"] is JObject cu && cu.Count > 0;
        var hasParams = obj["Parameters"] is JObject pr && pr.Count > 0;
        var eqCount = obj["Equipment"] is JObject eqObj ? eqObj.Count : 0;

        var parts = new List<string>();
        if (hasEquip) parts.Add($"{eqCount} gear slots");
        if (hasCust) parts.Add("Customize");
        if (hasParams) parts.Add("Parameters (stripped in Bone-Safe mode)");
        var detail = parts.Count > 0 ? string.Join(" · ", parts) : "empty design";
        var label = string.IsNullOrWhiteSpace(name) ? formatLabel : $"{name} ({formatLabel})";
        return $"Valid Glamourer design: {label} — {detail}";
    }
}
