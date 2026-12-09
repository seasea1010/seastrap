namespace Seastrap.Utility
{
    /// <summary>
    /// Preserves a build that failed integrity verification instead of
    /// deleting it: the staged tree is moved to
    /// Paths.Quarantine\&lt;versionGuid&gt;-&lt;yyyyMMdd-HHmmss&gt;\build
    /// with report.json (the serialized IntegrityReport) and report.txt
    /// (human-readable, Japanese) next to it, so the suspect bytes stay
    /// available for inspection.
    ///
    /// Evidence is never deleted silently: if the move and the
    /// copy fallback both fail, the staged tree is left exactly where
    /// it was and null is returned (the reports are still written to
    /// the quarantine folder when possible). This never throws.
    /// </summary>
    public static class BuildQuarantine
    {
        private const string LOG_IDENT = "BuildQuarantine";

        /// <summary>
        /// Moves <paramref name="stagedRoot"/> into quarantine and
        /// writes the verification reports beside it. Returns the
        /// quarantine folder path, or null when the build could not be
        /// moved (it is then left in place, untouched).
        /// </summary>
        public static string? Quarantine(string stagedRoot, string versionGuid, IntegrityReport report)
        {
            try
            {
                return QuarantineInternal(stagedRoot, versionGuid, report);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Quarantine failed unexpectedly for {versionGuid}; staged build left in place at {stagedRoot}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static string? QuarantineInternal(string stagedRoot, string versionGuid, IntegrityReport report)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string folderName = $"{SanitizeForPath(versionGuid)}-{stamp}";
            string quarantineFolder = Path.Combine(Paths.Quarantine, folderName);

            // same-second repeat quarantines of the same GUID get a
            // numeric suffix instead of colliding.
            for (int suffix = 2; Directory.Exists(quarantineFolder) || File.Exists(quarantineFolder); suffix++)
                quarantineFolder = Path.Combine(Paths.Quarantine, $"{folderName}-{suffix}");

            try
            {
                Directory.CreateDirectory(quarantineFolder);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not create quarantine folder {quarantineFolder}; staged build left in place at {stagedRoot}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Quarantining failed build {versionGuid} from {stagedRoot} to {quarantineFolder}");

            bool moved = MoveBuild(stagedRoot, Path.Combine(quarantineFolder, "build"));

            // reports are written either way: even when the move failed,
            // the findings themselves are evidence worth keeping.
            WriteReports(quarantineFolder, versionGuid, report, moved ? null : stagedRoot);

            if (!moved)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Could not move staged build {stagedRoot} into quarantine; it was left in place untouched. Reports saved to {quarantineFolder}");
                return null;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Quarantined build {versionGuid} at {quarantineFolder}");
            return quarantineFolder;
        }

        private static bool MoveBuild(string stagedRoot, string destination)
        {
            if (!Directory.Exists(stagedRoot))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Staged build folder does not exist: {stagedRoot}");
                return false;
            }

            try
            {
                Directory.Move(stagedRoot, destination);
                return true;
            }
            catch (Exception ex)
            {
                // most commonly a cross-volume move (staging on another
                // drive than Base): fall back to copy + delete.
                App.Logger.WriteLine(LOG_IDENT, $"Direct move to {destination} failed; falling back to copy");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            try
            {
                CopyDirectory(stagedRoot, destination);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Copy to {destination} failed; staged build left in place at {stagedRoot}");
                App.Logger.WriteException(LOG_IDENT, ex);

                // remove the partial copy so it is not mistaken for the
                // complete evidence; the original is untouched. if even
                // this fails, log it -- still never touch the original.
                try
                {
                    if (Directory.Exists(destination))
                        SafeDirectoryDelete.DeleteRecursive(destination);
                }
                catch (Exception cleanupEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not remove partial quarantine copy at {destination}");
                    App.Logger.WriteException(LOG_IDENT, cleanupEx);
                }

                return false;
            }

            // copy is complete: the evidence now exists in quarantine.
            // removing the staged original is best-effort -- if it is
            // locked, leave it and say so loudly rather than failing
            // the whole quarantine.
            try
            {
                SafeDirectoryDelete.DeleteRecursive(stagedRoot);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Build copied to quarantine but the staged original could not be deleted and remains at {stagedRoot}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return true;
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.EnumerateFiles(source))
            {
                // never copy through a link: the evidence copy
                // must contain the suspect tree, not whatever a
                // planted link points at outside it
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping linked file in quarantine copy: {file}");
                    continue;
                }

                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
            }

            foreach (string dir in Directory.EnumerateDirectories(source))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping linked folder in quarantine copy: {dir}");
                    continue;
                }

                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
            }
        }

        private static void WriteReports(string quarantineFolder, string versionGuid, IntegrityReport report, string? leftInPlaceAt)
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                options.Converters.Add(new JsonStringEnumConverter());
                File.WriteAllText(Path.Combine(quarantineFolder, "report.json"),
                    JsonSerializer.Serialize(report, options));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not write report.json");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            try
            {
                File.WriteAllText(Path.Combine(quarantineFolder, "report.txt"),
                    BuildTextReport(versionGuid, report, leftInPlaceAt), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not write report.txt");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string BuildTextReport(string versionGuid, IntegrityReport report, string? leftInPlaceAt)
        {
            var sb = new StringBuilder();

            sb.AppendLine("ビルド隔離レポート");
            sb.AppendLine("==================");
            sb.AppendLine($"バージョン GUID: {versionGuid}");
            sb.AppendLine($"チェック日時: {report.CheckedAt:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"総合判定: {(report.Passed ? "合格" : "不合格（隔離）")}");

            if (leftInPlaceAt is not null)
                sb.AppendLine($"注意: ビルドの移動に失敗したため、元の場所にそのまま残しています: {leftInPlaceAt}");

            sb.AppendLine();
            sb.AppendLine("レイヤー別結果");
            sb.AppendLine("--------------");

            if (report.Layers.Count == 0)
            {
                sb.AppendLine("（レイヤー結果なし）");
            }
            else
            {
                foreach (IntegrityLayerResult layer in report.Layers)
                {
                    sb.AppendLine($"- {layer.Layer}: {VerdictText(layer.Verdict)}" +
                        $"（チェックしたファイル数: {layer.FilesChecked}、コード: {layer.SummaryCode}）");

                    if (!String.IsNullOrEmpty(layer.Detail))
                        sb.AppendLine($"  詳細: {layer.Detail}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("検出事項");
            sb.AppendLine("--------");

            if (report.Findings.Count == 0)
            {
                sb.AppendLine("（検出事項なし）");
            }
            else
            {
                foreach (IntegrityFinding finding in report.Findings)
                {
                    sb.AppendLine($"- ファイル: {finding.RelativePath}");
                    sb.AppendLine($"  レイヤー: {finding.Layer}");
                    sb.AppendLine($"  理由コード: {finding.ReasonCode}");
                    sb.AppendLine($"  詳細: {finding.Detail}");
                }
            }

            return sb.ToString();
        }

        private static string VerdictText(IntegrityVerdict verdict) => verdict switch
        {
            IntegrityVerdict.Passed => "合格",
            IntegrityVerdict.Failed => "不合格",
            IntegrityVerdict.Skipped => "スキップ",
            _ => verdict.ToString()
        };

        private static string SanitizeForPath(string value)
        {
            if (String.IsNullOrEmpty(value))
                return "unknown-version";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(value.Length);

            foreach (char c in value)
                sb.Append(invalid.Contains(c) ? '-' : c);

            string sanitized = sb.ToString().Trim().TrimEnd('.');
            return sanitized.Length == 0 ? "unknown-version" : sanitized;
        }
    }
}
