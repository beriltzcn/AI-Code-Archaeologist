using System.Diagnostics;
using System.Text.Json;

namespace CodeArchaeologist.Services;

public record GraphNode(string Id, string Name, string Type, string Ext, int Lines);
public record GraphLink(string Source, string Target);
public record RepoMetadata(string Name, string Description, string Language, int Stars);
public record RepoLoadResult(RepoMetadata Metadata, List<GraphNode> Nodes, List<GraphLink> Links, List<string> FilePaths);

public class RepoService(IHttpClientFactory httpClientFactory)
{
    public string? CurrentRepoPath { get; private set; }
    public RepoLoadResult? CurrentRepo { get; private set; }

    public async Task<RepoLoadResult> LoadAsync(string repoUrlOrPath)
    {
        string localPath;
        RepoMetadata metadata;

        if (Directory.Exists(repoUrlOrPath))
        {
            localPath = repoUrlOrPath;
            metadata = new(Path.GetFileName(localPath), "Yerel .NET Projesi", "C#", 0);
        }
        else
        {
            var (owner, repo) = ParseGitHubUrl(repoUrlOrPath);
            localPath = Path.Combine(Path.GetTempPath(), "CodeArchaeologistRepos", $"{owner}_{repo}");

            if (!Directory.Exists(localPath))
                await CloneRepoAsync($"https://github.com/{owner}/{repo}.git", localPath);

            metadata = await FetchGitHubMetadataAsync(owner, repo);
        }

        CurrentRepoPath = localPath;
        CurrentRepo = BuildGraph(localPath, metadata);
        return CurrentRepo;
    }

    public string GetRepoContextSummary()
    {
        if (CurrentRepo is null || CurrentRepoPath is null)
            return "Henüz bir repository yüklenmedi.";

        var filesSample = string.Join("\n", CurrentRepo.FilePaths.Take(120));
        var readmePath = Directory.GetFiles(CurrentRepoPath, "README*", SearchOption.TopDirectoryOnly).FirstOrDefault();
        var readme = readmePath is not null ? File.ReadAllText(readmePath) : "";
        if (readme.Length > 3000) readme = readme[..3000] + "\n...";

        return $"""
            Repo: {CurrentRepo.Metadata.Name} ({CurrentRepo.Metadata.Language})
            Açıklama: {CurrentRepo.Metadata.Description}
            Dosya Ağacı (ilk 120):
            {filesSample}

            README Özeti:
            {readme}
            """;
    }

    private static RepoLoadResult BuildGraph(string rootPath, RepoMetadata metadata)
    {
        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".git", "bin", "obj", "node_modules", ".vs", ".idea", "packages" };

        var nodes = new List<GraphNode>();
        var links = new List<GraphLink>();
        var filePaths = new List<string>();
        var addedDirs = new HashSet<string>();

        nodes.Add(new(".", metadata.Name, "folder", "", 0));
        addedDirs.Add(".");

        void Scan(string dir)
        {
            if (nodes.Count >= 300) return;

            foreach (var subDir in Directory.GetDirectories(dir))
            {
                var dirName = Path.GetFileName(subDir);
                if (ignoredDirs.Contains(dirName)) continue;

                var rel = Path.GetRelativePath(rootPath, subDir).Replace('\\', '/');
                var parent = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
                if (string.IsNullOrEmpty(parent)) parent = ".";

                if (addedDirs.Add(rel))
                {
                    nodes.Add(new(rel, dirName, "folder", "", 0));
                    links.Add(new(parent, rel));
                }
                Scan(subDir);
            }

            foreach (var file in Directory.GetFiles(dir))
            {
                if (nodes.Count >= 300) break;
                var rel = Path.GetRelativePath(rootPath, file).Replace('\\', '/');
                var parent = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
                if (string.IsNullOrEmpty(parent)) parent = ".";

                var ext = Path.GetExtension(file).ToLowerInvariant();
                var lines = ext is ".cs" or ".json" or ".md" or ".csproj" ? File.ReadLines(file).Count() : 0;

                nodes.Add(new(rel, Path.GetFileName(file), "file", ext, lines));
                links.Add(new(parent, rel));
                filePaths.Add(rel);
            }
        }

        Scan(rootPath);
        return new(metadata, nodes, links, filePaths);
    }

    private static async Task CloneRepoAsync(string gitUrl, string targetDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
        var psi = new ProcessStartInfo("git", $"clone --depth 50 \"{gitUrl}\" \"{targetDir}\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Git clone hatası: {err}");
    }

    private async Task<RepoMetadata> FetchGitHubMetadataAsync(string owner, string repo)
    {
        try
        {
            var client = httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CodeArchaeologist");
            using var doc = await client.GetFromJsonAsync<JsonDocument>($"https://api.github.com/repos/{owner}/{repo}");
            var root = doc!.RootElement;
            return new(
                $"{owner}/{repo}",
                root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                root.TryGetProperty("language", out var l) ? l.GetString() ?? "C#" : "C#",
                root.TryGetProperty("stargazers_count", out var s) ? s.GetInt32() : 0
            );
        }
        catch
        {
            return new($"{owner}/{repo}", "GitHub Repository", "C#", 0);
        }
    }

    private static (string Owner, string Repo) ParseGitHubUrl(string url)
    {
        var parts = url.Trim().TrimEnd('/').Replace(".git", "").Split('/');
        if (parts.Length < 2) throw new ArgumentException("Geçerli bir GitHub URL'si girin.");
        return (parts[^2], parts[^1]);
    }
}
