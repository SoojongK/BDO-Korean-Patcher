namespace BdoKoreanPatcher.ClientInspector;

/// <summary>
/// Compares a previous and current ClientSnapshot, classifying all changes and
/// independently tracking English (Reference) vs. German/French (CandidateDestination).
/// </summary>
public static class SnapshotComparer
{
    public static SnapshotComparisonResult Compare(ClientSnapshot previous, ClientSnapshot current)
    {
        var result = new SnapshotComparisonResult();

        if (!previous.IsConsistent || !current.IsConsistent)
        {
            result.IsInconclusive = true;
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.Inconclusive,
                "One or both snapshots are inconsistent (metadata changed or errors occurred during inspection); comparison is inconclusive."));
            return result;
        }

        if (!string.Equals(previous.GameDirectory, current.GameDirectory, StringComparison.OrdinalIgnoreCase))
        {
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.InstallationIdentityChanged,
                $"Installation directory changed: '{previous.GameDirectory}' -> '{current.GameDirectory}'."));
        }

        if (!string.Equals(previous.Region, current.Region, StringComparison.OrdinalIgnoreCase))
        {
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.RegionChanged,
                $"Region changed: '{previous.Region}' -> '{current.Region}'."));
        }

        if (!string.Equals(previous.SteamBuildId, current.SteamBuildId, StringComparison.Ordinal))
        {
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.SteamBuildChanged,
                $"Steam Build ID changed: '{previous.SteamBuildId}' -> '{current.SteamBuildId}'."));
        }

        if (previous.AdsVersion != current.AdsVersion)
        {
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.AdsVersionChanged,
                $"ADS version changed: {previous.AdsVersion} -> {current.AdsVersion}."));
        }

        if (!string.Equals(previous.CurrentLanguage, current.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
        {
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.LanguageSettingChanged,
                $"Language setting changed: '{previous.CurrentLanguage}' -> '{current.CurrentLanguage}'."));
        }

        var prevByFile = previous.LocalizationFiles.ToDictionary(
            f => f.Filename, StringComparer.OrdinalIgnoreCase);
        var currByFile = current.LocalizationFiles.ToDictionary(
            f => f.Filename, StringComparer.OrdinalIgnoreCase);

        var allFilenames = prevByFile.Keys
            .Union(currByFile.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

        foreach (string filename in allFilenames)
        {
            bool inPrev = prevByFile.TryGetValue(filename, out var prevFile);
            bool inCurr = currByFile.TryGetValue(filename, out var currFile);

            if (!inPrev && inCurr && currFile is not null)
            {
                RecordFileChange(
                    result,
                    new SnapshotChange(
                        SnapshotChangeKind.FileAdded,
                        $"Localization file added: {currFile.Filename} (lang={currFile.LanguageCode}, role={currFile.Role}, version={currFile.Version}).",
                        currFile.LanguageCode,
                        currFile.Role));
                continue;
            }

            if (inPrev && !inCurr && prevFile is not null)
            {
                RecordFileChange(
                    result,
                    new SnapshotChange(
                        SnapshotChangeKind.FileRemoved,
                        $"Localization file removed: {prevFile.Filename} (lang={prevFile.LanguageCode}, role={prevFile.Role}).",
                        prevFile.LanguageCode,
                        prevFile.Role));
                continue;
            }

            if (prevFile is null || currFile is null) continue;

            if (!currFile.Exists)
            {
                RecordFileChange(
                    result,
                    new SnapshotChange(
                        SnapshotChangeKind.FileMissing,
                        $"Localization file missing on disk: {currFile.Filename} (lang={currFile.LanguageCode}, role={currFile.Role}).",
                        currFile.LanguageCode,
                        currFile.Role));
                continue;
            }

            if (prevFile.Version != currFile.Version)
            {
                RecordFileChange(
                    result,
                    new SnapshotChange(
                        SnapshotChangeKind.LocalizationVersionChanged,
                        $"{currFile.Filename} version changed: {prevFile.Version} -> {currFile.Version}.",
                        currFile.LanguageCode,
                        currFile.Role));
            }

            bool contentChanged =
                !prevFile.Exists ||
                prevFile.SizeBytes != currFile.SizeBytes ||
                !string.Equals(prevFile.Sha256, currFile.Sha256, StringComparison.OrdinalIgnoreCase);

            if (contentChanged)
            {
                RecordFileChange(
                    result,
                    new SnapshotChange(
                        SnapshotChangeKind.FileContentChanged,
                        $"{currFile.Filename} content changed (size: {prevFile.SizeBytes} -> {currFile.SizeBytes}, sha256 changed).",
                        currFile.LanguageCode,
                        currFile.Role));
            }
        }

        if (result.Changes.Count == 0)
        {
            result.HasChanges = false;
            result.Changes.Add(new SnapshotChange(
                SnapshotChangeKind.NoChangesDetected,
                "No changes detected between previous and current snapshots."));
        }
        else
        {
            result.HasChanges = true;
        }

        return result;
    }

    private static void RecordFileChange(SnapshotComparisonResult result, SnapshotChange change)
    {
        result.Changes.Add(change);

        if (change.Role == LocalizationRole.Reference)
        {
            result.ReferenceLocalizationChanged = true;
        }
        else if (change.Role == LocalizationRole.CandidateDestination &&
                 !string.IsNullOrWhiteSpace(change.LanguageCode) &&
                 !result.ChangedCandidateDestinations.Contains(change.LanguageCode, StringComparer.OrdinalIgnoreCase))
        {
            result.ChangedCandidateDestinations.Add(change.LanguageCode);
        }
    }
}
