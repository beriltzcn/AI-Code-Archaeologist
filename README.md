# AI Code Archaeologist

An interactive **.NET 11** codebase explorer and AI architect that turns any GitHub or local C# repository into a navigable dependency graph, semantic vector index, and agentic Q&A workspace.

Instead of feeding raw text dumps into an LLM, **Code Archaeologist** parses C# code with **Roslyn**, resolves Dependency Injection (`Interface → Implementation`) flows, indexes methods with **Gemini Embeddings**, and equips the AI agent with real code-inspection and impact-analysis tools.

![AI Code Archaeologist UI](docs/screenshot.png)

---

## Key Features

- **Roslyn Architecture & DI Flow Graph:** Parses `.cs` syntax trees via `Microsoft.CodeAnalysis.CSharp` (without requiring target repo compilation), classifies `Controller`, `Service`, `Repository / DbContext`, and `Model` layers, and resolves constructor / primary-constructor DI dependencies into an interactive **D3.js** directed graph.
- **Visual & Analytical Blast Radius:** Click any node in *Architecture Flow* to highlight its upstream callers and downstream dependencies on the graph, or ask the AI which endpoints and handlers are affected by changing a class.
- **Agentic Tool Calling (`Microsoft.Extensions.AI`):** Equipped with 5 autonomous C# tools via `AIFunctionFactory`:
  - `ReadFileContent` — reads real source lines with path-traversal protection
  - `SearchInCode` — fast symbol and keyword search across `.cs` files
  - `SemanticCodeSearch` — conceptual RAG vector search
  - `AnalyzeBlastRadius` — BFS traversal over the Roslyn dependency graph
  - `GetRepoHotspots` — analyzes Git commit frequency (`git log`) alongside Roslyn dependency/method density
- **Semantic Code Search (RAG):** Chunks C# methods and types semantically via Roslyn, embeds them using `gemini-embedding-001` (768 dimensions), caches vectors locally, and ranks matches using Cosine Similarity.
- **Resilient Model Fallback:** Automatically fails over across `gemini-3.6-flash` → `gemini-3.8-flash` → `gemini-3.5-flash-lite` on transient demand spikes, rate limits, or timeouts.
- **Bilingual RepoX-Inspired UI (`TR | EN`):** 3-panel dark workspace with a file tree, interactive File/Roslyn graph switcher, RAG search box, and a resizable Markdown chat panel (`⤢` toggle + drag handle) showing live tool-call badges.

---

## Architecture

```mermaid
flowchart LR
    UI["3-Panel Web UI (D3.js + Marked.js)"] --> API["ASP.NET Core Minimal API (.NET 11)"]
    API --> Repo["RepoService (Git Clone + File Graph)"]
    API --> Roslyn["RoslynAnalyzerService (C# AST & DI Graph)"]
    API --> RAG["CodeRagService (gemini-embedding-001 + Cosine Search)"]
    API --> AI["IChatClient (Microsoft.Extensions.AI + Google.GenAI)"]
    AI --> Tools["ArchaeologistTools (ReadFile, Search, RAG, BlastRadius, Hotspots)"]
    Tools --> Repo
    Tools --> Roslyn
    Tools --> RAG
```

---

## Tech Stack

- **Backend:** .NET 11, ASP.NET Core Minimal API
- **Code Analysis:** Roslyn (`Microsoft.CodeAnalysis.CSharp`)
- **AI & Embeddings:** `Microsoft.Extensions.AI`, `Google.GenAI` (`gemini-3.6-flash` / `gemini-3.8-flash`, `gemini-embedding-001`)
- **Frontend:** Vanilla HTML/CSS/JS, D3.js v7, Marked.js
- **VCS Integration:** Git CLI (`git clone`, `git log`)

---

## Getting Started

### Prerequisites
- [.NET 11 SDK](https://dotnet.microsoft.com/) (or compatible .NET SDK)
- [Git](https://git-scm.com/)
- A [Google AI Studio API Key](https://aistudio.google.com/apikey)

### Run Locally (PowerShell)

```powershell
git clone https://github.com/beriltzcn/AI-Code-Archaeologist.git
cd AI-Code-Archaeologist

$env:GEMINI_API_KEY="YOUR_GEMINI_API_KEY"
dotnet run
```

Open the URL printed in the terminal (e.g. `http://localhost:5xxx`), paste a GitHub repository URL such as `https://github.com/jasontaylordev/CleanArchitecture`, and click **Analyze**.

---

## Project Structure

```text
CodeArchaeologist/
├── Program.cs                          # Minimal API endpoints, DI & model fallback
├── CodeArchaeologist.csproj            # .NET 11 web project & NuGet dependencies
├── Services/
│   ├── RepoService.cs                  # Git cloning, GitHub metadata & file graph
│   ├── RoslynAnalyzerService.cs        # C# AST parsing & DI dependency graph
│   ├── CodeRagService.cs               # Roslyn chunking, embeddings & cosine search
│   └── ArchaeologistTools.cs           # Agentic AI tools & BFS blast radius
├── docs/
│   └── screenshot.png                  # Application UI screenshot
└── wwwroot/
    └── index.html                      # 3-panel RepoX-style UI (TR/EN)
```
