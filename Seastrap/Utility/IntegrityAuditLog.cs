namespace Seastrap.Utility
{
    /// <summary>
    /// Append-only audit trail of integrity verifications, plus the
    /// Japanese plain-text rendering of a report for export/copy.
    ///
    /// Every verification (pass or fail) can be recorded as one
    /// JSON line in Paths.Base\IntegrityAuditLog.jsonl:
    /// timestamp, version GUID, caller-supplied source description
    /// (e.g. which archive source / CDN path produced the build),
    /// overall pass/fail, per-layer verdicts, and the findings
    /// count with their reason codes. The full finding details
    /// stay in the report/quarantine files; the audit line is the
    /// compact "what was checked, from where, with what outcome"
    /// record that survives across attempts.
    ///
    /// The file rotates at ~5 MB: the current file is renamed to
    /// IntegrityAuditLog.jsonl.1 (replacing any previous .1) and a
    /// fresh file is started, so at most ~10 MB is kept.
    ///
    /// Append is thread-safe and never throws: losing an audit
    /// line must never break a verification or a deploy.
    /// </summary>
    public static class IntegrityAuditLog
    {
        private const string LOG_IDENT = "IntegrityAuditLog";
        private const string LogFileName = "IntegrityAuditLog.jsonl";
        private const long MaxLogBytes = 5L * 1024 * 1024;

        // Bound one audit line even for a pathological report:
        // reason codes are de-duplicated with counts, and the
        // per-finding list is capped (the count stays exact).
        private const int MaxFindingsInLine = 200;
        private const int MaxSourceLength = 500;

        private static readonly object Gate = new();

        public static string LogPath => Path.Combine(Paths.Base, LogFileName);

        /// <summary>
        /// Append one audit line for <paramref name="report"/>.
        /// <paramref name="sourceDescription"/> names where the
        /// build came from (archive source, CDN, cache, ...); it
        /// is recorded verbatim (truncated) and must not contain
        /// secrets. Never throws.
        /// </summary>
        public static void Append(IntegrityReport report, string sourceDescription)
        {
            try
            {
                if (report is null || !Paths.Initialized)
                    return;

                string line = BuildAuditLine(report, sourceDescription ?? "");

                lock (Gate)
                {
                    Directory.CreateDirectory(Paths.Base);
                    RotateIfNeeded();
                    // no BOM: JSONL parsers expect the first line
                    // to start with '{'
                    File.AppendAllText(LogPath, line + "\n", new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not append to the integrity audit log");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // Caller must hold Gate.
        private static void RotateIfNeeded()
        {
            try
            {
                var info = new FileInfo(LogPath);

                if (info.Exists && info.Length >= MaxLogBytes)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
            }
            catch (Exception ex)
            {
                // rotation failure must not lose the new line:
                // AppendAllText below still runs and the file
                // simply grows past the cap until rotation works.
                App.Logger.WriteLine(LOG_IDENT, "Integrity audit log rotation failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string BuildAuditLine(IntegrityReport report, string sourceDescription)
        {
            var layers = (report.Layers ?? new List<IntegrityLayerResult>())
                .Select(layer => new Dictionary<string, object?>
                {
                    ["layer"] = layer.Layer.ToString(),
                    ["verdict"] = layer.Verdict.ToString(),
                    ["filesChecked"] = layer.FilesChecked,
                    ["summaryCode"] = layer.SummaryCode ?? ""
                })
                .ToList();

            List<IntegrityFinding> findings = report.Findings ?? new List<IntegrityFinding>();

            var reasonCodes = findings
                .GroupBy(f => f.ReasonCode ?? "", StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new Dictionary<string, object?>
                {
                    ["reasonCode"] = g.Key,
                    ["count"] = g.Count()
                })
                .ToList();

            var findingEntries = findings
                .Take(MaxFindingsInLine)
                .Select(f => new Dictionary<string, object?>
                {
                    ["relativePath"] = f.RelativePath ?? "",
                    ["layer"] = f.Layer.ToString(),
                    ["reasonCode"] = f.ReasonCode ?? ""
                })
                .ToList();

            string source = sourceDescription.Length > MaxSourceLength
                ? sourceDescription.Substring(0, MaxSourceLength)
                : sourceDescription;

            var entry = new Dictionary<string, object?>
            {
                ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["versionGuid"] = report.VersionGuid ?? "",
                ["checkedAt"] = report.CheckedAt.ToString("o", CultureInfo.InvariantCulture),
                ["source"] = source,
                ["passed"] = report.Passed,
                ["layers"] = layers,
                ["findingsCount"] = findings.Count,
                ["reasonCodes"] = reasonCodes,
                ["findings"] = findingEntries,
                ["findingsTruncated"] = findings.Count > MaxFindingsInLine
            };

            return JsonSerializer.Serialize(entry);
        }

        /// <summary>
        /// Japanese plain-text rendering of a report, for the
        /// clipboard / .txt export in the integration UI. Layer
        /// names are matched by enum member name (not by enum
        /// value) so layers added later still render readably
        /// before this formatter learns their Japanese name.
        /// </summary>
        public static string FormatReportJapanese(IntegrityReport report)
        {
            if (report is null)
                return "（整合性チェックのレポートがありません）";

            var sb = new StringBuilder();

            sb.AppendLine("ビルド整合性チェック レポート");
            sb.AppendLine("==============================");
            sb.AppendLine($"バージョン GUID: {report.VersionGuid}");
            sb.AppendLine($"チェック日時: {report.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"総合判定: {(report.Passed ? "合格" : "不合格")}");
            sb.AppendLine();
            sb.AppendLine("レイヤー別結果");
            sb.AppendLine("--------------");

            List<IntegrityLayerResult> layers = report.Layers ?? new List<IntegrityLayerResult>();

            if (layers.Count == 0)
            {
                sb.AppendLine("（レイヤー結果なし）");
            }
            else
            {
                foreach (IntegrityLayerResult layer in layers)
                {
                    sb.AppendLine($"- {LayerNameJapanese(layer.Layer)}: {VerdictTextJapanese(layer.Verdict)}" +
                        $"（チェックしたファイル数: {layer.FilesChecked}、コード: {layer.SummaryCode}）");

                    if (!String.IsNullOrEmpty(layer.Detail))
                        sb.AppendLine($"  詳細: {layer.Detail}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("検出事項");
            sb.AppendLine("--------");

            List<IntegrityFinding> findings = report.Findings ?? new List<IntegrityFinding>();

            if (findings.Count == 0)
            {
                sb.AppendLine("（検出事項なし）");
            }
            else
            {
                const int maxFindingsShown = 500;

                foreach (IntegrityFinding finding in findings.Take(maxFindingsShown))
                {
                    sb.AppendLine($"- ファイル: {finding.RelativePath}");
                    sb.AppendLine($"  レイヤー: {LayerNameJapanese(finding.Layer)}");
                    sb.AppendLine($"  理由コード: {finding.ReasonCode}");

                    if (!String.IsNullOrEmpty(finding.Detail))
                        sb.AppendLine($"  詳細: {finding.Detail}");
                }

                if (findings.Count > maxFindingsShown)
                    sb.AppendLine($"（ほか {findings.Count - maxFindingsShown} 件の検出事項は省略しました）");
            }

            return sb.ToString();
        }

        private static string LayerNameJapanese(IntegrityLayer layer) => layer.ToString() switch
        {
            "Authenticode" => "署名（Authenticode）",
            "PeAnomaly" => "PE・ファイル異常チェック",
            "HashPin" => "ハッシュ固定（前回検証との一致）",
            "Defender" => "Microsoft Defender スキャン",
            "VirusTotal" => "VirusTotal 照会",
            "ClamAv" => "ClamAV スキャン",
            "HybridAnalysis" => "Hybrid Analysis 照会",
            "MetaDefender" => "MetaDefender 照会",
            "ExtraReputation" => "追加の評判照会（Hybrid Analysis / MetaDefender）",
            "SelfIntegrity" => "Tide 自体の整合性",
            _ => layer.ToString()
        };

        private static string VerdictTextJapanese(IntegrityVerdict verdict) => verdict switch
        {
            IntegrityVerdict.Passed => "合格",
            IntegrityVerdict.Failed => "不合格",
            IntegrityVerdict.Skipped => "スキップ",
            _ => verdict.ToString()
        };
    }
}
