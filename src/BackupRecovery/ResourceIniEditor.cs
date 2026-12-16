using System.Text;
using System.Text.RegularExpressions;

namespace BdoKoreanPatcher.BackupRecovery;

public sealed record ResourceIniUpdatePlan(
    bool Succeeded,
    bool AlreadyConfigured,
    string? PreviousRes,
    string? NewRes,
    string? StagedFilePath,
    string? ErrorMessage);

/// <summary>
/// Safe, format-preserving editor for Black Desert Online's Resource.ini.
/// Modifies ONLY [SERVICE] RES while preserving UTF-8 BOM, line endings,
/// comments, whitespace, and all unrelated sections/keys.
/// </summary>
public static partial class ResourceIniEditor
{
    [GeneratedRegex(@"^(\s*RES\s*=\s*)([^\r\n;#]*?)(\s*(?:[;#].*)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex ResLineRegex();

    public static (bool Found, string? Value, string? Error) ReadCurrentRes(string resourceIniPath)
    {
        if (!File.Exists(resourceIniPath))
        {
            return (false, null, $"Resource.ini not found: {resourceIniPath}");
        }

        try
        {
            byte[] raw = File.ReadAllBytes(resourceIniPath);
            string text = DecodePreservingBom(raw, out _);
            bool inService = false;

            foreach (string line in SplitLinesPreservingNewlines(text))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    inService = string.Equals(trimmed[1..^1].Trim(), "SERVICE", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (inService)
                {
                    Match m = ResLineRegex().Match(line.TrimEnd('\r', '\n'));
                    if (m.Success)
                    {
                        return (true, m.Groups[2].Value.Trim(), null);
                    }
                }
            }

            return (false, null, "Resource.ini is malformed: missing [SERVICE] RES entry.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null, $"Resource.ini is inaccessible: {ex.Message}");
        }
    }

    /// <summary>
    /// Prepares a staged copy of Resource.ini with [SERVICE] RES updated to
    /// <paramref name="desiredRes"/> (default "_DE_"). If already configured,
    /// performs NO write and sets AlreadyConfigured = true.
    /// </summary>
    public static ResourceIniUpdatePlan PrepareUpdate(
        string resourceIniPath,
        string stagedOutputPath,
        string desiredRes = "_DE_")
    {
        if (!File.Exists(resourceIniPath))
        {
            return new ResourceIniUpdatePlan(false, false, null, null, null, $"Resource.ini not found: {resourceIniPath}");
        }

        try
        {
            byte[] raw = File.ReadAllBytes(resourceIniPath);
            string text = DecodePreservingBom(raw, out bool hasBom);
            List<string> lines = SplitLinesPreservingNewlines(text);

            bool inService = false;
            bool foundRes = false;
            string? previousRes = null;

            for (int i = 0; i < lines.Count; i++)
            {
                string fullLine = lines[i];
                string lineEnding = ExtractLineEnding(fullLine);
                string body = fullLine[..^lineEnding.Length];
                string trimmed = body.Trim();

                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    inService = string.Equals(trimmed[1..^1].Trim(), "SERVICE", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (inService && !foundRes)
                {
                    Match m = ResLineRegex().Match(body);
                    if (m.Success)
                    {
                        foundRes = true;
                        previousRes = m.Groups[2].Value.Trim();

                        if (string.Equals(previousRes, desiredRes, StringComparison.OrdinalIgnoreCase))
                        {
                            return new ResourceIniUpdatePlan(true, AlreadyConfigured: true, previousRes, desiredRes, null, null);
                        }

                        lines[i] = m.Groups[1].Value + desiredRes + m.Groups[3].Value + lineEnding;
                    }
                }
            }

            if (!foundRes)
            {
                return new ResourceIniUpdatePlan(false, false, null, null, null,
                    "Resource.ini is malformed: missing [SERVICE] RES entry.");
            }

            string updatedText = string.Concat(lines);
            byte[] textBytes = Encoding.UTF8.GetBytes(updatedText);
            byte[] outBytes = hasBom ? [0xEF, 0xBB, 0xBF, .. textBytes] : textBytes;

            string? dir = Path.GetDirectoryName(stagedOutputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(stagedOutputPath, outBytes);

            return new ResourceIniUpdatePlan(true, AlreadyConfigured: false, previousRes, desiredRes, stagedOutputPath, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ResourceIniUpdatePlan(false, false, null, null, null, $"Resource.ini is inaccessible: {ex.Message}");
        }
    }

    /// <summary>
    /// Restores [SERVICE] RES to <paramref name="previousRes"/> ONLY if the
    /// current value still matches <paramref name="expectedCurrentRes"/>.
    /// Returns (Restored, SkippedBecauseExternallyChanged, Error).
    /// </summary>
    public static (bool Restored, bool PreservedExternalChange, string? Error) RestorePreviousResIfUnchanged(
        string resourceIniPath,
        string expectedCurrentRes,
        string previousRes)
    {
        var (found, currentRes, err) = ReadCurrentRes(resourceIniPath);
        if (!found)
        {
            return (false, false, err);
        }

        if (!string.Equals(currentRes, expectedCurrentRes, StringComparison.OrdinalIgnoreCase))
        {
            // User or external tool changed the language; preserve their current preference.
            return (false, true, null);
        }

        string tempPath = Path.Combine(
            Path.GetDirectoryName(resourceIniPath)!,
            $".Resource.ini.{Guid.NewGuid():N}.tmp");
        try
        {
            var plan = PrepareUpdate(resourceIniPath, tempPath, previousRes);
            if (!plan.Succeeded)
            {
                return (false, false, plan.ErrorMessage);
            }

            if (!plan.AlreadyConfigured && plan.StagedFilePath is not null)
            {
                StorageSafety.CopyFileAtomically(plan.StagedFilePath, resourceIniPath);
            }

            return (true, false, null);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    /// <summary>
    /// Evaluates whether the in-game language guidance banner should be shown
    /// by comparing the detected in-game language (from Resource.ini) against
    /// the actually installed destination slot (never a hardcoded language).
    /// </summary>
    public static (bool ShowGuide, string Message) EvaluateLanguageGuidance(
        bool isInstalledAndIntact,
        string? installedDestinationCode,
        string? detectedResourceIniRes)
    {
        if (!isInstalledAndIntact || string.IsNullOrWhiteSpace(installedDestinationCode))
        {
            return (false, string.Empty);
        }

        string installed = installedDestinationCode.Trim().ToLowerInvariant();
        string? detected = string.IsNullOrWhiteSpace(detectedResourceIniRes)
            ? null
            : detectedResourceIniRes.Trim().Trim('_').ToLowerInvariant();

        if (string.Equals(installed, detected, StringComparison.OrdinalIgnoreCase))
        {
            return (false, string.Empty);
        }

        string targetDisplay = installed switch
        {
            "en" => "영어(English)",
            "de" => "독일어(German)",
            "fr" => "프랑스어(French)",
            "sp" => "스페인어(Spanish)",
            _ => installed.ToUpperInvariant()
        };

        string msg = detected is null
            ? $"인게임 언어를 확인할 수 없습니다. 게임 내 설정에서 언어를 {targetDisplay}(으)로 선택하면 한국어로 표시됩니다."
            : $"현재 인게임 언어는 {detected.ToUpperInvariant()}입니다. 게임 내 설정에서 언어를 {targetDisplay}(으)로 선택하면 한국어로 표시됩니다.";

        return (true, msg);
    }

    private static string DecodePreservingBom(byte[] raw, out bool hasBom)
    {
        hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        return Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
    }

    private static List<string> SplitLinesPreservingNewlines(string text)
    {
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }
        return lines;
    }

    private static string ExtractLineEnding(string line)
    {
        if (line.EndsWith("\r\n", StringComparison.Ordinal)) return "\r\n";
        if (line.EndsWith('\n')) return "\n";
        return string.Empty;
    }
}
