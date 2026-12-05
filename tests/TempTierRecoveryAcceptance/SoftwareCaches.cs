using System.Diagnostics;
using FolderLens;

internal static class SoftwareCaches
{
    internal static void Verify()
    {
        const FileAttributes directoryLink = FileAttributes.ReparsePoint;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string fixture = Directory.CreateTempSubdirectory("FolderLens-SoftwareCaches-").FullName;
        string local = Directory.CreateDirectory(Path.Join(fixture, "Local")).FullName;
        string roaming = Directory.CreateDirectory(Path.Join(fixture, "Roaming")).FullName;
        string temp = Directory.CreateDirectory(Path.Join(local, "Temp")).FullName;
        string aside = Directory.CreateDirectory(Path.Join(fixture, "outside")).FullName;
        string? link = null;
        try
        {
            bool? steam = false;
            int steamProbe = 0, startOnSteamProbe = 2;
            var service = new TempPreviewService(local, temp, browserRunning: _ => false, roamingAppData: roaming,
                softwareRunning: exes => exes.Contains("steam.exe") ? ++steamProbe == startOnSteamProbe ? true : steam :
                    exes.Any(exe => exe is "dwm.exe" or "nvcontainer.exe" or "AMDRSServ.exe" or
                        "NVIDIA App.exe" or "NVIDIA Share.exe" or "RadeonSoftware.exe"));
            var recovery = new TempRecoveryService(service);
            var plain = FileAt(local, "Temp", "legacy.tmp");
            var wer = FileAt(local, "Microsoft", "Windows", "WER", "ReportArchive", "fixture.wer");
            _ = FileAt(local, "Microsoft", "Windows", "WER", "ReportQueue", "queued.wer");
            _ = FileAt(local, "D3DSCache", "shader.bin");
            var steamPath = FileAt(local, "Steam", "htmlcache", "Cache", "Cache_Data", "steam-cache-bin");
            var codePath = FileAt(roaming, "Code", "Cache", "Cache_Data", "nested", "vs-cache-bin");
            _ = FileAt(local, "npm-cache", "_cacache", "content-v2", "npm-cache-bin");
            _ = FileAt(local, "pip", "Cache", "http-v2", "pip-cache-bin");
            foreach (var disallowed in new[]
            {
                FileAt(local, "Steam", "htmlcache", "Preferences"), FileAt(local, "Steam", "htmlcache", "Cookies"),
                FileAt(roaming, "Code", "Extensions", "ordinary-cache-bin"),
                FileAt(roaming, "Code", "Cache", "Cache_Data", "Credentials", "ordinary-cache-bin"),
                FileAt(roaming, "Code", "Cache", "Cache_Data", "id_rsa"),
                FileAt(roaming, "Code", "Cache", "Cache_Data", "Login Data-journal"),
                FileAt(roaming, "Code", "Cache", "Cache_Data", "UpdateCache", "ordinary-cache-bin"),
                FileAt(local, "npm-cache", "_npx", "log.bin"), FileAt(local, "pip", "Cache", "signing.pfx")
            }) Check(File.Exists(disallowed), "fixture setup");
            var fresh = FileAt(roaming, "Code", "GPUCache", "new-gpu-cache");
            File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow);
            _ = FileAt(aside, "escape-cache-bin");
            link = Path.Join(roaming, "Code", "Cache", "Cache_Data", "linked-cache");
            using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"""/d /c mklink /J "{link}" "{aside}" """)
                { UseShellExecute = false, CreateNoWindow = true }))
            { process!.WaitForExit(); Check(process.ExitCode == 0, "isolated junction fixture"); }
            Check((File.GetAttributes(link) & directoryLink) != 0, "fixture must be a junction");

            var old = service.ScanTiered(7, budget.Token);
            Check(old.Groups.Count == 6 && old.Items.Single().FullPath == plain,
                "default and existing AI scanner scope never enumerate the new roots");
            var metadata = service.ScanTiered(7, budget.Token, metadataOnlyNameFilter: _ => true, includeSoftwareCaches: true);
            Check(metadata.Groups.Count == 6 && metadata.Items.Count == 0, "metadata-only caller cannot opt into wider cache scope");
            var beganClosed = Scan();
            Check(beganClosed.Items.All(x => x.FullPath != steamPath) && beganClosed.Items.Any(x => x.FullPath == codePath),
                "a product started mid-scan stays read-only while other roots keep independently verified candidates");
            steam = null;
            Check(Scan().Items.All(x => x.FullPath != steamPath), "unknown process status never stages");
            steam = false;
            var scan = Scan();
            Check(scan.Failure is null && scan.Groups.Count == 10 && scan.Items.Count == 8 &&
                scan.Items.Any(x => x.FullPath == wer && x.Witness?.Rule == TempSourceRule.WindowsReports) &&
                scan.Items.Any(x => x.Name == "shader.bin" && x.Witness?.Rule == TempSourceRule.ShaderCaches) &&
                scan.Items.Count(x => x.Witness?.Rule == TempSourceRule.DeveloperCaches) == 2 &&
                scan.Items.Count(x => x.Witness?.Rule == TempSourceRule.AppCaches) == 2,
                "only allowlisted fixed categories with old, ordinary files participate");
            Check(scan.Items.All(row => !row.FullPath.Contains("escape-cache-bin") && !row.FullPath.Contains("Credentials") &&
                !row.FullPath.Contains("UpdateCache") && row.FullPath != fresh), "unsafe names, timestamps, and links are omitted");

            var selectedSteam = scan.Items.Single(x => x.FullPath == steamPath);
            steam = true;
            Check(!recovery.Stage(selectedSteam).Success && File.Exists(steamPath), "process launch after preview blocks commit");
            steam = false;
            startOnSteamProbe = steamProbe + 2;
            Check(!recovery.Stage(selectedSteam).Success && steamProbe == startOnSteamProbe &&
                File.Exists(steamPath) && recovery.List().Items.Count == 0, "software process launch at the commit-time guard does not move files");
            var row = scan.Items.Single(x => x.FullPath == codePath);
            Check(recovery.Stage(row).Success && !File.Exists(codePath), "Roaming source moves only into the fixture store");
            var persisted = new TempRecoveryService(service);
            var saved = persisted.List().Items.Single();
            Check(saved.OriginalPath == codePath && saved.Rule == TempSourceRule.AppCaches, "Roaming origin and classification survive reopening");

            // Keep the actual cache and nested directory IDs, while replacing the
            // same-spelled Roaming anchor. The persisted anchor must still reject it.
            string displacedRoaming = Path.Join(fixture, "original-roaming");
            Directory.Move(roaming, displacedRoaming);
            Directory.CreateDirectory(roaming);
            Directory.Move(Path.Join(displacedRoaming, "Code"), Path.Join(roaming, "Code"));
            Check(!persisted.Restore(saved).Success && !File.Exists(codePath), "same cache identity under a replaced Roaming anchor is not authorized");
            Directory.Move(Path.Join(roaming, "Code"), Path.Join(displacedRoaming, "Code"));
            Directory.Delete(roaming);
            Directory.Move(displacedRoaming, roaming);

            File.WriteAllText(codePath, "replacement");
            Check(!persisted.Restore(saved).Success && File.ReadAllText(codePath) == "replacement", "Roaming restore cannot overwrite");
            File.Delete(codePath);
            Check(persisted.Restore(saved).Success && File.ReadAllText(codePath) == "vs-cache-bin", "Roaming restore verifies original file identity and anchor");
            Check(File.ReadAllText(Path.Join(aside, "escape-cache-bin")) == "escape-cache-bin", "outside file untouched");

            string newWer = FileAt(local, "Microsoft", "Windows", "WER", "ReportQueue", "recent.wer");
            string[] vendorShaders =
            [
                FileAt(local, "NVIDIA", "DXCache", "nvidia-dx.bin"), FileAt(local, "NVIDIA", "GLCache", "nvidia-gl.bin"),
                FileAt(local, "AMD", "DxCache", "amd.bin")
            ];
            string[] lockedShaders =
            [
                FileAt(local, "D3DSCache", "locked.bin"), FileAt(local, "NVIDIA", "DXCache", "locked.bin"),
                FileAt(local, "NVIDIA", "GLCache", "locked.bin"), FileAt(local, "AMD", "DxCache", "locked.bin")
            ];
            string freshDev = FileAt(local, "pip", "Cache", "recent-code.bin");
            string thumb = FileAt(local, "Microsoft", "Windows", "Explorer", "thumbcache_32.db");
            string[] recentFiles = [newWer, freshDev, thumb, .. vendorShaders, .. lockedShaders];
            foreach (string path in recentFiles)
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-16));
            string[] recentCaches = [newWer, .. vendorShaders, freshDev, fresh];
            using (new FileStream(lockedShaders[0], FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(lockedShaders[1], FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(lockedShaders[2], FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(lockedShaders[3], FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var zero = service.ScanTiered(0, budget.Token, includeSoftwareCaches: true);
                var day = service.ScanTiered(1, budget.Token, includeSoftwareCaches: true);
                Check(recentCaches.All(path => zero.Items.Any(row => row.FullPath == path && row.Witness?.AgeDays == 0) &&
                    day.Items.All(row => row.FullPath != path)), "software/developer/WER/shader honor cardinal age; vendor panels don't block");
                Check(zero.Groups.Single(group => group.Rule == TempSourceRule.ShaderCaches) is { LockedCount: 4, BlockedByRunning: false } &&
                    zero.Items.All(row => !lockedShaders.Contains(row.FullPath)), "a sharing lock blocks an individual cache file in every shader root");
                var thumbRow = zero.Items.Single(row => row.FullPath == thumb);
                using (new FileStream(thumb, FileMode.Open, FileAccess.Read, FileShare.None))
                    Check(!recovery.Stage(thumbRow).Success && File.Exists(thumb), "a new thumbnail lock is rechecked at staging");
                Check(recovery.Stage(thumbRow).Success && !File.Exists(thumb), "unlocked thumbnail stages into recovery");
                var thumbnailCopy = persisted.List().Items.Single();
                Check(thumbnailCopy.Rule == TempSourceRule.ThumbnailCache && persisted.Restore(thumbnailCopy).Success && File.Exists(thumb),
                    "new zero-age thumbnail witness survives reopen and can be restored");
                foreach (string shader in vendorShaders)
                {
                    var shaderRow = zero.Items.Single(row => row.FullPath == shader);
                    using (new FileStream(shader, FileMode.Open, FileAccess.Read, FileShare.None))
                        Check(!recovery.Stage(shaderRow).Success && File.Exists(shader), "a new shader lock is rechecked at staging");
                    Check(recovery.Stage(shaderRow).Success && !File.Exists(shader), "unlocked shader stages while its vendor panel is present");
                    Check(persisted.Restore(persisted.List().Items.Single()).Success && File.Exists(shader), "zero-age shader record is recoverable");
                }
            }

            DateTime oldTime = DateTime.UtcNow.AddDays(-9);
            (string Root, string Suffix)[] capRoots =
            [
                (temp, ".tmp"), (Path.Join(local, "CrashDumps"), ".dmp"),
                (Path.GetDirectoryName(wer)!, ".wer"), (Path.Join(local, "D3DSCache"), ".bin"),
                (Path.GetDirectoryName(steamPath)!, ".bin"), (Path.Join(local, "pip", "Cache"), ".bin")
            ];
            foreach (var (root, suffix) in capRoots)
            {
                Directory.CreateDirectory(root);
                for (int i = 0; i < 700; ++i)
                {
                    string candidate = Path.Join(root, "synthetic-cap-" + i + suffix);
                    File.WriteAllText(candidate, "cap");
                    File.SetLastWriteTimeUtc(candidate, oldTime);
                }
            }
            var capped = Scan();
            Check(capped.Items.Count == 3500 && capped.Groups.Sum(group => group.EligibleCount) == 3500 &&
                capped.Groups.Sum(group => group.EligibleBytes) == capped.Items.Sum(row => (decimal)row.Bytes) &&
                capped.Groups.Any(group => group.Reason?.Contains("3500", StringComparison.Ordinal) == true),
                "all new and old roots share one 3500-row cap, honest exact subtotals, and visible limit");
            Console.WriteLine("PASS: fixed software catalog, process guards, per-file vendor shader lock/restore, Roaming stage/reopen/no-overwrite.");

            TempPreviewResult Scan() => service.ScanTiered(1, budget.Token, includeSoftwareCaches: true);
        }
        finally
        {
            if (link is not null && Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(fixture, recursive: true);
        }
    }

    private static string FileAt(string anchor, params string[] parts)
    {
        var name = Path.Join(anchor, Path.Join(parts));
        Directory.CreateDirectory(Path.GetDirectoryName(name)!);
        File.WriteAllText(name, parts[^1]);
        File.SetLastWriteTimeUtc(name, DateTime.UtcNow.AddDays(-9));
        return name;
    }

    private static void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
}
