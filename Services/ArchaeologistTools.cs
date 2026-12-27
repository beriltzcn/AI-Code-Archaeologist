using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;

namespace CodeArchaeologist.Services;

public class ArchaeologistTools(RepoService repoService, RoslynAnalyzerService roslyn, CodeRagService ragService)
{
    public IList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(ReadFileContent),
        AIFunctionFactory.Create(SearchInCode),
        AIFunctionFactory.Create(SemanticCodeSearch),
        AIFunctionFactory.Create(AnalyzeBlastRadius),
        AIFunctionFactory.Create(GetRepoHotspots)
    ];

    [Description("Anlamsal/kavramsal arama yapar (RAG Vector Search). Kelime tam geçmese bile ilgili C# metotlarını bulur (ör. 'authentication flow', 'validation', 'error handling').")]
    public async Task<string> SemanticCodeSearch(
        [Description("Aranan kavram veya davranış açıklaması")] string concept)
    {
        var hits = await ragService.SearchAsync(concept, topK: 5);
        if (hits.Count == 0)
            return "Anlamsal vektör indeksi boş veya eşleşme bulunamadı.";

        return string.Join("\n\n", hits.Select(h =>
            $"[{h.Score:P0}] {h.SymbolName} ({h.FilePath}:{h.StartLine}-{h.EndLine})\n{h.Preview}"));
    }

    [Description("Yüklü repository içindeki bir dosyanın gerçek kaynak kodunu satır numaralarıyla okur.")]
    public string ReadFileContent(
        [Description("Repo köküne göre göreli dosya yolu (ör. src/Api/Program.cs)")] string relativePath,
        [Description("Okumaya başlanacak satır numarası (1-tabanlı)")] int startLine = 1,
        [Description("En fazla kaç satır okunacağı (maksimum 150)")] int maxLines = 120)
    {
        var root = repoService.CurrentRepoPath;
        if (string.IsNullOrEmpty(root)) return "Henüz bir repository yüklenmedi.";

        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return "Hata: Repo klasörü dışındaki dosyalara erişilemez.";

        if (!File.Exists(fullPath))
            return $"Dosya bulunamadı: {relativePath}";

        startLine = Math.Max(1, startLine);
        maxLines = Math.Clamp(maxLines, 1, 150);

        var lines = File.ReadLines(fullPath)
            .Skip(startLine - 1)
            .Take(maxLines)
            .Select((line, idx) => $"{startLine + idx}: {line}");

        return $"--- {relativePath} (satır {startLine}+) ---\n" + string.Join("\n", lines);
    }

    [Description("C# dosyalarında belirli bir sınıf, metot, attribute veya anahtar kelimeyi arar.")]
    public string SearchInCode(
        [Description("Aranacak kelime veya sembol adı")] string keyword)
    {
        var root = repoService.CurrentRepoPath;
        if (string.IsNullOrEmpty(root)) return "Henüz bir repository yüklenmedi.";
        if (string.IsNullOrWhiteSpace(keyword)) return "Arama kelimesi boş olamaz.";

        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules" };
        var matches = new List<string>();

        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => ignored.Contains(p)))
                continue;

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            int lineNo = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNo++;
                if (line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add($"{rel}:{lineNo}: {line.Trim()}");
                    if (matches.Count >= 25) break;
                }
            }
            if (matches.Count >= 25) break;
        }

        return matches.Count == 0
            ? $"'{keyword}' için eşleşme bulunamadı."
            : string.Join("\n", matches);
    }

    [Description("Verilen sınıf değişirse hangi üst sınıfların/endpointlerin etkileneceğini (Blast Radius) ve alt bağımlılıklarını çıkarır.")]
    public string AnalyzeBlastRadius(
        [Description("Analiz edilecek sınıf adı (ör. OrderService)")] string className)
    {
        var arch = roslyn.CurrentArchitecture;
        if (arch is null) return "Mimari analiz verisi henüz oluşturulmadı.";

        var target = arch.Nodes.FirstOrDefault(n => n.Name.Equals(className, StringComparison.OrdinalIgnoreCase));
        if (target is null) return $"'{className}' sınıfı Roslyn grafiğinde bulunamadı.";

        var upstream = TraverseBfs(target.Id, arch.Edges, reverse: true);
        var downstream = TraverseBfs(target.Id, arch.Edges, reverse: false);

        var sb = new StringBuilder();
        sb.AppendLine($"Sınıf: [{target.Layer}] {target.Name} ({target.FilePath}:{target.Line})");
        sb.AppendLine($"Metotlar: {string.Join(", ", target.Methods)}");
        sb.AppendLine($"Yukarı Yönlü Etki (Bu sınıf değişirse etkilenecekler - {upstream.Count}): {(upstream.Count == 0 ? "Yok" : string.Join(", ", upstream))}");
        sb.AppendLine($"Aşağı Yönlü Bağımlılıklar ({downstream.Count}): {(downstream.Count == 0 ? "Yok" : string.Join(", ", downstream))}");
        return sb.ToString();
    }

    [Description("Git geçmişine göre en sık değişen (hotspot) dosyaları ve en karmaşık/bağımlılığı yüksek sınıfları döndürür.")]
    public string GetRepoHotspots()
    {
        var root = repoService.CurrentRepoPath;
        if (string.IsNullOrEmpty(root)) return "Henüz bir repository yüklenmedi.";

        var sb = new StringBuilder();

        // 1. Git commit frekansı
        try
        {
            var psi = new ProcessStartInfo("git", "log -n 50 --name-only --pretty=format:")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(3000);

                var topChanged = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(f => f)
                    .OrderByDescending(g => g.Count())
                    .Take(8)
                    .Select(g => $"- {g.Key} ({g.Count()} commit)")
                    .ToList();

                if (topChanged.Count > 0)
                {
                    sb.AppendLine("En sık değişen C# dosyaları (son 50 commit):");
                    sb.AppendLine(string.Join("\n", topChanged));
                }
            }
        }
        catch { /* git geçmişi yoksa aşağıdaki Roslyn metrikleri yeterli */ }

        // 2. Roslyn bağımlılık ve metot yoğunluğu
        if (roslyn.CurrentArchitecture is { } arch)
        {
            var fanIn = arch.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.Count());
            var complexNodes = arch.Nodes
                .Select(n => new { n.Name, n.Layer, n.FilePath, MethodCount = n.Methods.Count, UsedBy = fanIn.GetValueOrDefault(n.Id) })
                .OrderByDescending(x => x.UsedBy * 2 + x.MethodCount)
                .Take(8)
                .Select(x => $"- [{x.Layer}] {x.Name} ({x.FilePath}) | {x.MethodCount} metot, {x.UsedBy} sınıf buna bağımlı");

            sb.AppendLine("\nMimari yoğunluk (kritik/kalabalık sınıflar):");
            sb.AppendLine(string.Join("\n", complexNodes));
        }

        return sb.Length == 0 ? "Hotspot verisi bulunamadı." : sb.ToString();
    }

    private static List<string> TraverseBfs(string startId, List<ArchEdge> edges, bool reverse)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startId };
        var queue = new Queue<string>();
        var result = new List<string>();
        queue.Enqueue(startId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var nextIds = reverse
                ? edges.Where(e => e.Target.Equals(current, StringComparison.OrdinalIgnoreCase)).Select(e => e.Source)
                : edges.Where(e => e.Source.Equals(current, StringComparison.OrdinalIgnoreCase)).Select(e => e.Target);

            foreach (var next in nextIds)
            {
                if (visited.Add(next))
                {
                    result.Add(next);
                    queue.Enqueue(next);
                }
            }
        }

        return result;
    }
}
