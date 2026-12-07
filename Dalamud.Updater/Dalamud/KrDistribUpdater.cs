using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Serilog;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Dalamud.Updater
{
    /// <summary>
    /// Fetches the portable KR Dalamud build published by CI to
    /// <c>pulip/dalamud-distrib</c>. The launcher keeps the local
    /// <c>addon/Hooks/&lt;version&gt;</c> copy as its fallback, so a failed check
    /// (offline, no package yet, hash mismatch) never blocks injection.
    /// </summary>
    internal static class KrDistribUpdater
    {
        // Pages first, raw GitHub as a fallback for when Pages is not enabled yet.
        private static readonly string[] Bases =
        {
            "https://pulip.github.io/dalamud-distrib/kr",
            "https://raw.githubusercontent.com/pulip/dalamud-distrib/main/kr",
        };

        private static readonly HttpClient VersionClient = CreateClient(TimeSpan.FromSeconds(15));
        private static readonly HttpClient DownloadClient = CreateClient(TimeSpan.FromMinutes(15));

        internal sealed class VersionInfo
        {
            public string AssemblyVersion { get; set; }
            public string SupportedGameVer { get; set; }
            public string RuntimeVersion { get; set; }
            public bool RuntimeRequired { get; set; }
            public string Package { get; set; }
            public string Hash { get; set; }
            public string GitSha { get; set; }
            public string Revision { get; set; }
        }

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            var client = new HttpClient { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Dalamud.Updater-KR/1.0");
            client.DefaultRequestHeaders.CacheControl =
                new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            return client;
        }

        /// <summary>
        /// Returns the installed directory when a newer package was downloaded,
        /// or null when the local build is current / no package is available.
        /// </summary>
        public static async Task<DirectoryInfo> EnsureLatestAsync(
            DirectoryInfo addonDirectory,
            string localVersion,
            Action<string> status)
        {
            var version = await GetVersionAsync().ConfigureAwait(false);
            if (version == null || string.IsNullOrWhiteSpace(version.AssemblyVersion))
                return null;

            var hooks = new DirectoryInfo(Path.Combine(addonDirectory.FullName, "Hooks"));
            hooks.Create();
            var target = new DirectoryInfo(Path.Combine(hooks.FullName, version.AssemblyVersion));

            if (target.Exists && IsUsable(target))
            {
                Log.Information("[KR] Distrib version {Version} is already installed", version.AssemblyVersion);
                return null;
            }

            if (Compare(localVersion, version.AssemblyVersion) > 0)
            {
                Log.Information("[KR] Local {Local} is newer than distrib {Remote}, keeping it",
                                localVersion, version.AssemblyVersion);
                return null;
            }

            Log.Information("[KR] Downloading {Version} ({GameVer})",
                            version.AssemblyVersion, version.SupportedGameVer);
            status?.Invoke("KR Dalamud 내려받는 중...");

            var packagePath = Path.Combine(Path.GetTempPath(),
                                           "dalamud-kr-" + Guid.NewGuid().ToString("N"));
            var staging = target.FullName + ".tmp";
            try
            {
                var installed = false;

                // Prefer the package named in version, but keep a zip fallback
                // for version files published before the 7z migration.
                foreach (var packageName in GetPackageNames(version))
                {
                    try
                    {
                        await DownloadAsync(packageName, packagePath).ConfigureAwait(false);
                        VerifyHash(packagePath, version.Hash);
                        ExtractPackage(packageName, packagePath, staging);

                        if (!File.Exists(Path.Combine(staging, "Dalamud.Injector.exe")) ||
                            !File.Exists(Path.Combine(staging, "Dalamud.dll")))
                        {
                            throw new InvalidDataException(
                                "KR distrib package is missing Dalamud binaries.");
                        }

                        installed = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[KR] Could not install {Package}", packageName);
                    }
                }

                if (!installed)
                    throw new IOException("No usable KR distrib package could be installed.");

                if (target.Exists)
                    target.Delete(true);
                Directory.Move(staging, target.FullName);
            }
            finally
            {
                try
                {
                    if (File.Exists(packagePath))
                        File.Delete(packagePath);
                }
                catch
                {
                    // ignored: temp cleanup must not mask the real result
                }
            }

            Log.Information("[KR] Installed {Version}", version.AssemblyVersion);
            status?.Invoke("KR Dalamud " + version.AssemblyVersion + " 준비 완료");
            return target;
        }

        private static async Task<VersionInfo> GetVersionAsync()
        {
            Exception lastError = null;

            foreach (var baseUrl in Bases)
            {
                try
                {
                    var json = await VersionClient.GetStringAsync(baseUrl + "/version").ConfigureAwait(false);
                    var version = JsonConvert.DeserializeObject<VersionInfo>(json);
                    if (version != null && !string.IsNullOrWhiteSpace(version.AssemblyVersion))
                        return version;

                    Log.Warning("[KR] Distrib version at {Url} has no AssemblyVersion", baseUrl);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Log.Warning(ex, "[KR] Could not read version from {Url}", baseUrl);
                }
            }

            if (lastError != null)
                Log.Warning(lastError, "[KR] No usable KR distrib version");

            return null;
        }

        private static string[] GetPackageNames(VersionInfo version)
        {
            if (!string.IsNullOrWhiteSpace(version.Package))
                return new[] { version.Package };

            // Distributions created before the 7z switch had no Package field.
            return new[] { "latest.7z", "latest.zip" };
        }

        private static async Task DownloadAsync(string packageName, string path)
        {
            Exception lastError = null;

            foreach (var baseUrl in Bases)
            {
                try
                {
                    using (var response = await DownloadClient
                               .GetAsync(baseUrl + "/" + packageName,
                                         HttpCompletionOption.ResponseHeadersRead)
                               .ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = File.Create(path))
                        {
                            await input.CopyToAsync(output).ConfigureAwait(false);
                        }
                    }

                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Log.Warning(ex, "[KR] Could not download {Package} from {Url}",
                                packageName, baseUrl);
                }
            }

            throw new IOException(
                $"Could not download the KR Dalamud package ({packageName}).", lastError);
        }

        private static void ExtractPackage(string packageName, string packagePath, string staging)
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);

            if (packageName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(staging);
                using (var archive = SevenZipArchive.OpenArchive(packagePath, new ReaderOptions()))
                {
                    // 0.48.0+ validates directory entries, so a crafted archive
                    // cannot escape the staging directory.
                    archive.WriteToDirectory(
                        staging,
                        new ExtractionOptions
                        {
                            ExtractFullPath = true,
                            Overwrite = true,
                            CheckCrc = true,
                        });
                }
            }
            else if (packageName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(packagePath, staging);
            }
            else
            {
                throw new InvalidDataException("Unsupported KR distrib package: " + packageName);
            }
        }

        private static void VerifyHash(string path, string expected)
        {
            if (string.IsNullOrWhiteSpace(expected))
            {
                Log.Warning("[KR] Distrib version has no Hash; skipping package verification");
                return;
            }

            using (var md5 = MD5.Create())
            using (var stream = File.OpenRead(path))
            {
                var actual = BitConverter.ToString(md5.ComputeHash(stream))
                                        .Replace("-", string.Empty)
                                        .ToUpperInvariant();
                if (!string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"KR distrib hash mismatch: expected {expected}, got {actual}.");
                }
            }
        }

        private static bool IsUsable(DirectoryInfo directory) =>
            File.Exists(Path.Combine(directory.FullName, "Dalamud.Injector.exe")) &&
            File.Exists(Path.Combine(directory.FullName, "Dalamud.dll"));

        private static int Compare(string left, string right)
        {
            var leftVersion = ParseNumericVersion(left);
            var rightVersion = ParseNumericVersion(right);

            if (leftVersion != null && rightVersion != null)
                return leftVersion.CompareTo(rightVersion);

            return string.Compare(left ?? string.Empty, right ?? string.Empty,
                                 StringComparison.OrdinalIgnoreCase);
        }

        private static Version ParseNumericVersion(string value)
        {
            var match = Regex.Match(value ?? string.Empty, @"^\d+(?:\.\d+){1,3}");
            return match.Success && Version.TryParse(match.Value, out var parsed) ? parsed : null;
        }
    }
}
