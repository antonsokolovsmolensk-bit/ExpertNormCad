using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Creates a user-reviewed diagnostics archive and uploads it to the private diagnostics repository.
    /// The GitHub token is supplied for one upload only and is never persisted.
    /// </summary>
    public static class GitHubDiagnosticsEngine
    {
        public const string Repository = "antonsokolovsmolensk-bit/ExpertNormCAD-Diagnostics";
        private static readonly Uri ApiRoot = new("https://api.github.com/");

        public static string CreatePackage(
            string reportPath,
            string outputDirectory,
            string? projectSnapshotPath,
            IEnumerable<string>? attachments,
            IDictionary<string, string> projectSummary)
        {
            Directory.CreateDirectory(outputDirectory);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string work = Path.Combine(outputDirectory, "diagnostics_" + stamp);
            Directory.CreateDirectory(work);

            string report = File.ReadAllText(reportPath, Encoding.UTF8);
            report = RedactSecrets(report);
            File.WriteAllText(Path.Combine(work, "session.md"), report, new UTF8Encoding(false));

            var manifest = new
            {
                application = "ExpertNormCAD",
                applicationVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown",
                createdLocal = DateTimeOffset.Now.ToString("O"),
                operatingSystem = Environment.OSVersion.ToString(),
                processArchitecture = Environment.Is64BitProcess ? "x64" : "x86",
                framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                projectSummary,
                includesProjectSnapshot = !string.IsNullOrWhiteSpace(projectSnapshotPath) && File.Exists(projectSnapshotPath),
                attachmentCount = attachments?.Count(File.Exists) ?? 0
            };
            File.WriteAllText(Path.Combine(work, "manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            // Only list runtime files. Do not copy binaries, settings, credentials or user documents.
            var runtimeFiles = Directory.EnumerateFiles(AppDomain.CurrentDomain.BaseDirectory, "*", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(f => new[] { ".exe", ".dll", ".json", ".config", ".cs", ".xaml", ".csproj" }
                    .Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                .Select(f => $"{Path.GetRelativePath(AppDomain.CurrentDomain.BaseDirectory, f.FullName)}\t{f.Length} bytes")
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            File.WriteAllLines(Path.Combine(work, "runtime-structure.txt"), runtimeFiles, new UTF8Encoding(false));

            if (!string.IsNullOrWhiteSpace(projectSnapshotPath) && File.Exists(projectSnapshotPath))
                File.Copy(projectSnapshotPath, Path.Combine(work, "project-snapshot.json"), false);

            string attachmentsDir = Path.Combine(work, "user-exports");
            foreach (string file in (attachments ?? Array.Empty<string>()).Where(File.Exists))
            {
                Directory.CreateDirectory(attachmentsDir);
                string safeName = Path.GetFileName(file);
                string destination = Path.Combine(attachmentsDir, safeName);
                if (File.Exists(destination))
                    destination = Path.Combine(attachmentsDir, Path.GetFileNameWithoutExtension(safeName) + "_" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(safeName));
                File.Copy(file, destination, false);
            }

            string zipPath = Path.Combine(outputDirectory, $"ExpertNormCAD_Diagnostics_{stamp}.zip");
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(work, zipPath, CompressionLevel.Optimal, false);
            Directory.Delete(work, true);
            return zipPath;
        }

        private static string RedactSecrets(string text)
        {
            text = Regex.Replace(text, @"(?i)(token|password|passwd|secret|api[_-]?key|authorization)(\s*[:=]\s*)([^,\s|]+)", "$1$2[REDACTED]");
            text = Regex.Replace(text, @"gh[pousr]_[A-Za-z0-9_]{20,}", "[REDACTED_GITHUB_TOKEN]");
            text = Regex.Replace(text, @"github_pat_[A-Za-z0-9_]{20,}", "[REDACTED_GITHUB_TOKEN]");
            text = Regex.Replace(text, @"(?i)bearer\s+[A-Za-z0-9._~+/-]+=*", "Bearer [REDACTED]");
            return text;
        }

        public static async Task<string> UploadAsync(string zipPath, string token, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(zipPath)) throw new FileNotFoundException("Архив диагностики не найден.", zipPath);
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Не указан GitHub token.", nameof(token));

            var info = new FileInfo(zipPath);
            if (info.Length > 90 * 1024 * 1024)
                throw new InvalidOperationException("Архив превышает безопасный лимит 90 МБ. Уберите крупные вложения и повторите.");

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string uploadId = stamp + "_" + Guid.NewGuid().ToString("N");
            string folder = "uploads/" + uploadId;
            using var client = new HttpClient { BaseAddress = ApiRoot, Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExpertNormCAD-Diagnostics/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

            async Task PutFileAsync(string relativePath, byte[] bytes, string message)
            {
                string safePath = string.Join("/", relativePath.Split('/').Select(Uri.EscapeDataString));
                string apiPath = $"repos/{Repository}/contents/{folder}/{safePath}";
                string json = JsonSerializer.Serialize(new
                {
                    message,
                    content = Convert.ToBase64String(bytes),
                    branch = "main"
                });
                using var response = await client.PutAsync(apiPath,
                    new StringContent(json, Encoding.UTF8, "application/json"), cancellationToken);
                string responseText = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    string detail = responseText.Length > 1000 ? responseText[..1000] : responseText;
                    throw new InvalidOperationException($"GitHub не принял файл {relativePath}: {(int)response.StatusCode} ({response.ReasonPhrase}). Проверьте Contents: Read and write.\n{detail}");
                }
            }

            // Upload the complete archive for convenient download, then mirror text files as ordinary
            // repository files so the diagnostic contents can be opened and read directly in GitHub.
            await PutFileAsync("diagnostics.zip", await File.ReadAllBytesAsync(zipPath, cancellationToken),
                $"Diagnostics archive {stamp}");

            string[] readableExtensions = { ".md", ".json", ".txt", ".csv", ".dxf", ".xml", ".log" };
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string extension = Path.GetExtension(entry.Name);
                    if (!readableExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) || entry.Length > 20 * 1024 * 1024)
                        continue;

                    using var input = entry.Open();
                    using var memory = new MemoryStream();
                    await input.CopyToAsync(memory, cancellationToken);
                    await PutFileAsync(entry.FullName.Replace('\\', '/'), memory.ToArray(),
                        $"Diagnostics text file {stamp}: {entry.Name}");
                }
            }

            return $"https://github.com/{Repository}/tree/main/{folder}";
        }
    }
}
