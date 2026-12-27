using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeArchaeologist.Services;

public record CodeChunk(string Id, string SymbolName, string FilePath, int StartLine, int EndLine, string Code);
public record IndexedChunk(CodeChunk Chunk, float[] Vector);
public record SemanticSearchHit(string SymbolName, string FilePath, int StartLine, int EndLine, double Score, string Preview);

public class CodeRagService(Client genAiClient)
{
    private const string EmbeddingModel = "gemini-embedding-001";
    private const int Dimensions = 768;

    private List<IndexedChunk> _index = [];
    public int IndexedCount => _index.Count;
    public string StatusMessage { get; private set; } = "";

    public async Task<(int Count, string Status)> IndexRepoAsync(string rootPath)
    {
        var chunks = ExtractSemanticChunks(rootPath).Take(80).ToList();
        if (chunks.Count == 0)
        {
            _index = [];
            StatusMessage = "No C# chunks found";
            return (0, StatusMessage);
        }

        var cachePath = GetCachePath(rootPath);
        if (System.IO.File.Exists(cachePath))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<List<IndexedChunk>>(await System.IO.File.ReadAllTextAsync(cachePath));
                if (cached is { Count: > 0 })
                {
                    _index = cached;
                    StatusMessage = "Loaded from vector cache";
                    return (_index.Count, StatusMessage);
                }
            }
            catch { /* önbellek bozuksa yeniden üret */ }
        }

        var indexed = new List<IndexedChunk>();
        try
        {
            const int batchSize = 20;
            for (int i = 0; i < chunks.Count; i += batchSize)
            {
                var batch = chunks.Skip(i).Take(batchSize).ToList();
                var contents = batch.Select(c => new Content
                {
                    Parts = [new Part { Text = $"File: {c.FilePath}\nSymbol: {c.SymbolName}\n{c.Code}" }]
                }).ToList();

                var response = await genAiClient.Models.EmbedContentAsync(
                    model: EmbeddingModel,
                    contents: contents,
                    config: new EmbedContentConfig
                    {
                        OutputDimensionality = Dimensions,
                        TaskType = "RETRIEVAL_DOCUMENT"
                    });

                if (response.Embeddings is null) continue;

                for (int j = 0; j < Math.Min(batch.Count, response.Embeddings.Count); j++)
                {
                    var values = response.Embeddings[j].Values;
                    if (values is null) continue;
                    indexed.Add(new(batch[j], values.Select(v => (float)v).ToArray()));
                }
            }

            _index = indexed;
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await System.IO.File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(_index));
            StatusMessage = "Indexed";
            return (_index.Count, StatusMessage);
        }
        catch (Exception ex)
        {
            _index = indexed;
            StatusMessage = $"RAG index warning: {ex.Message}";
            return (_index.Count, StatusMessage);
        }
    }

    public async Task<List<SemanticSearchHit>> SearchAsync(string query, int topK = 5)
    {
        if (_index.Count == 0 || string.IsNullOrWhiteSpace(query))
            return [];

        var response = await genAiClient.Models.EmbedContentAsync(
            model: EmbeddingModel,
            contents: query,
            config: new EmbedContentConfig
            {
                OutputDimensionality = Dimensions,
                TaskType = "RETRIEVAL_QUERY"
            });

        var queryValues = response.Embeddings?.FirstOrDefault()?.Values;
        if (queryValues is null) return [];

        var queryVec = queryValues.Select(v => (float)v).ToArray();

        return _index
            .Select(item =>
            {
                var score = CosineSimilarity(queryVec, item.Vector);
                var preview = item.Chunk.Code.Length > 260 ? item.Chunk.Code[..260] + "..." : item.Chunk.Code;
                return new SemanticSearchHit(
                    item.Chunk.SymbolName,
                    item.Chunk.FilePath,
                    item.Chunk.StartLine,
                    item.Chunk.EndLine,
                    Math.Round(score, 4),
                    preview);
            })
            .OrderByDescending(h => h.Score)
            .Take(topK)
            .ToList();
    }

    private static IEnumerable<CodeChunk> ExtractSemanticChunks(string rootPath)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules", ".vs", "packages" };

        var files = Directory.EnumerateFiles(rootPath, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => ignored.Contains(p)));

        foreach (var file in files)
        {
            var text = System.IO.File.ReadAllText(file);
            var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
            var rel = Path.GetRelativePath(rootPath, file).Replace('\\', '/');

            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var methods = typeDecl.Members.OfType<MethodDeclarationSyntax>().ToList();
                if (methods.Count == 0)
                {
                    var span = typeDecl.GetLocation().GetLineSpan();
                    var code = TrimCode(typeDecl.ToFullString());
                    yield return new($"{rel}::{typeDecl.Identifier.Text}", typeDecl.Identifier.Text, rel,
                        span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, code);
                    continue;
                }

                foreach (var method in methods)
                {
                    var span = method.GetLocation().GetLineSpan();
                    var symbol = $"{typeDecl.Identifier.Text}.{method.Identifier.Text}";
                    var code = TrimCode(method.ToFullString());
                    yield return new($"{rel}::{symbol}:{span.StartLinePosition.Line + 1}", symbol, rel,
                        span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, code);
                }
            }
        }
    }

    private static string TrimCode(string code)
    {
        var trimmed = code.Trim();
        return trimmed.Length > 1500 ? trimmed[..1500] + "\n// ..." : trimmed;
    }

    private static double CosineSimilarity(float[] a, float[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        double dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < len; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        var denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom == 0 ? 0 : dot / denom;
    }

    private static string GetCachePath(string rootPath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rootPath)))[..12];
        return Path.Combine(Path.GetTempPath(), "CodeArchaeologistVectors", $"{hash}.json");
    }
}
