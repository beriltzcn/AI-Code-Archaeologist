using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeArchaeologist.Services;

public record ArchNode(string Id, string Name, string Layer, string FilePath, int Line, List<string> Methods);
public record ArchEdge(string Source, string Target, string Via);
public record ArchGraphResult(List<ArchNode> Nodes, List<ArchEdge> Edges);

public class RoslynAnalyzerService
{
    public ArchGraphResult? CurrentArchitecture { get; private set; }

    private static readonly HashSet<string> IgnoredDeps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ILogger", "IConfiguration", "IOptions", "IHostEnvironment", "IWebHostEnvironment",
        "IServiceProvider", "IMapper", "CancellationToken", "HttpClient", "string", "int", "bool"
    };

    public ArchGraphResult Analyze(string rootPath)
    {
        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".git", "bin", "obj", "node_modules", ".vs", "packages" };

        var csFiles = Directory.EnumerateFiles(rootPath, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          .Any(part => ignoredDirs.Contains(part)))
            .Take(400);

        var nodesByName = new Dictionary<string, ArchNode>(StringComparer.OrdinalIgnoreCase);
        var interfaceImpls = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var rawDeps = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in csFiles)
        {
            var code = File.ReadAllText(file);
            var tree = CSharpSyntaxTree.ParseText(code);
            var root = tree.GetCompilationUnitRoot();
            var relPath = Path.GetRelativePath(rootPath, file).Replace('\\', '/');

            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var name = typeDecl.Identifier.Text;
                var baseTypes = typeDecl.BaseList?.Types
                    .Select(t => CleanTypeName(t.Type.ToString()))
                    .ToList() ?? [];

                // Interface ise hangi somut sınıfların bunu implement ettiğini daha sonra bağlayacağız
                if (typeDecl is InterfaceDeclarationSyntax)
                    continue;

                foreach (var baseType in baseTypes)
                {
                    if (!interfaceImpls.TryGetValue(baseType, out var impls))
                    {
                        impls = [];
                        interfaceImpls[baseType] = impls;
                    }
                    impls.Add(name);
                }

                var methods = typeDecl.Members.OfType<MethodDeclarationSyntax>()
                    .Select(m => m.Identifier.Text)
                    .Distinct()
                    .Take(15)
                    .ToList();

                var layer = ClassifyLayer(typeDecl, name, baseTypes);
                var line = typeDecl.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

                nodesByName.TryAdd(name, new(name, name, layer, relPath, line, methods));

                // Hem Primary Constructor hem klasik Constructor parametrelerini topla
                var ctorParams = Enumerable.Empty<ParameterSyntax>()
                    .Concat(typeDecl.ParameterList?.Parameters ?? Enumerable.Empty<ParameterSyntax>())
                    .Concat(typeDecl.Members.OfType<ConstructorDeclarationSyntax>()
                        .SelectMany(c => c.ParameterList.Parameters));

                var deps = ctorParams
                    .Select(p => CleanTypeName(p.Type?.ToString() ?? ""))
                    .Where(d => !string.IsNullOrEmpty(d) && !IgnoredDeps.Contains(d))
                    .Distinct()
                    .ToList();

                rawDeps[name] = deps;
            }
        }

        // Interface -> Somut Sınıf köprüsü kurarak Edge (ok) listesi oluştur
        var edges = new List<ArchEdge>();
        var edgeSet = new HashSet<(string, string)>();

        foreach (var (sourceName, deps) in rawDeps)
        {
            foreach (var dep in deps)
            {
                if (interfaceImpls.TryGetValue(dep, out var impls))
                {
                    foreach (var impl in impls)
                    {
                        if (nodesByName.ContainsKey(impl) && edgeSet.Add((sourceName, impl)))
                            edges.Add(new(sourceName, impl, dep));
                    }
                }
                else if (nodesByName.ContainsKey(dep) && edgeSet.Add((sourceName, dep)))
                {
                    edges.Add(new(sourceName, dep, "direct"));
                }
            }
        }

        // D3 grafiğini boğmamak için bağlantılı veya önemli katman düğümlerini öne çıkar
        var connected = edges.SelectMany(e => new[] { e.Source, e.Target }).ToHashSet();
        var filteredNodes = nodesByName.Values
            .Where(n => connected.Contains(n.Id) || n.Layer is "Controller" or "Service" or "Repository")
            .Take(150)
            .ToList();

        var validIds = filteredNodes.Select(n => n.Id).ToHashSet();
        var validEdges = edges.Where(e => validIds.Contains(e.Source) && validIds.Contains(e.Target)).ToList();

        CurrentArchitecture = new(filteredNodes, validEdges);
        return CurrentArchitecture;
    }

    public string GetArchitectureSummary()
    {
        if (CurrentArchitecture is null || CurrentArchitecture.Nodes.Count == 0)
            return "Mimari analiz verisi yok.";

        var flows = CurrentArchitecture.Edges
            .Take(80)
            .Select(e => $"- {e.Source} -> {e.Target} (via {e.Via})");

        var layers = CurrentArchitecture.Nodes
            .Take(80)
            .Select(n => $"- [{n.Layer}] {n.Name} ({n.FilePath}:{n.Line}) | Metotlar: {string.Join(", ", n.Methods.Take(6))}");

        return $"""
            Roslyn Mimari Bağlantıları:
            {string.Join("\n", flows)}

            Sınıflar ve Katmanlar:
            {string.Join("\n", layers)}
            """;
    }

    private static string ClassifyLayer(TypeDeclarationSyntax typeDecl, string name, List<string> baseTypes)
    {
        var hasApiAttr = typeDecl.AttributeLists
            .SelectMany(a => a.Attributes)
            .Any(a => a.Name.ToString().Contains("ApiController"));

        if (hasApiAttr || name.EndsWith("Controller") || name.EndsWith("Endpoints") || baseTypes.Any(b => b.Contains("Controller")))
            return "Controller";

        if (name.EndsWith("Repository") || name.EndsWith("Repo") || name.EndsWith("DbContext") || name.EndsWith("Context") || baseTypes.Any(b => b.Contains("DbContext")))
            return "Repository";

        if (name.EndsWith("Service") || name.EndsWith("Handler") || name.EndsWith("Manager") || name.EndsWith("UseCase") || name.EndsWith("Worker"))
            return "Service";

        if (typeDecl is RecordDeclarationSyntax || name.EndsWith("Dto") || name.EndsWith("Entity") || name.EndsWith("Request") || name.EndsWith("Response"))
            return "Model";

        return "Other";
    }

    private static string CleanTypeName(string raw)
    {
        var clean = raw.Trim().TrimEnd('?');
        var lt = clean.IndexOf('<');
        if (lt > 0) clean = clean[..lt];
        var dot = clean.LastIndexOf('.');
        return dot >= 0 ? clean[(dot + 1)..] : clean;
    }
}
