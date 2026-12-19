using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zwcad.ControlMcp.Contracts;

namespace Zwcad.ControlMcp.Server;

internal sealed class RoslynCompiler
{
    private readonly Dictionary<string, IReadOnlyList<MetadataReference>> _references =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CompilationOutput> _compileCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _referenceLock = new();

    public CompilationOutput Compile(string code, string? zwcadDirectory = null)
    {
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Numerics;
            using System.Threading;
            using Zwcad.ControlMcp.Plugin;
            using ZwSoft.ZwCAD.ApplicationServices;
            using ZwSoft.ZwCAD.DatabaseServices;
            using ZwSoft.ZwCAD.EditorInput;
            using ZwSoft.ZwCAD.Geometry;
            using ZwSoft.ZwCAD.Runtime;

            namespace Zwcad.ControlMcp.Generated
            {
                public sealed class SubmittedScript : IZwcadScript
                {
                    public object Execute(ZwcadScriptContext Cad)
                    {
            #line 1 "submission.cs"
            {{code}}
            #line default
                        return null;
                    }
                }
            }
            """;

        var cacheKey = ComputeCacheKey(source, zwcadDirectory);
        lock (_referenceLock)
        {
            if (_compileCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }
        }

        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "ZwcadControlScript_" + Guid.NewGuid().ToString("N"),
            new[] { syntaxTree },
            GetReferences(zwcadDirectory),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false));

        using var peStream = new MemoryStream();
        var emit = compilation.Emit(peStream);
        var diagnostics = emit.Diagnostics
            .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Select(ToDiagnostic)
            .ToList();

        var output = emit.Success
            ? new CompilationOutput(peStream.ToArray(), diagnostics)
            : new CompilationOutput(null, diagnostics);
        lock (_referenceLock)
        {
            _compileCache[cacheKey] = output;
        }

        return output;
    }

    private static string ComputeCacheKey(string source, string? zwcadDirectory)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            (zwcadDirectory ?? string.Empty) + "\n" + source);
        var hash = sha.ComputeHash(bytes);
        return BitConverter.ToString(hash).Replace("-", string.Empty);
    }

    private static CompilationDiagnostic ToDiagnostic(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.GetLineSpan();
        return new CompilationDiagnostic
        {
            Id = diagnostic.Id,
            Severity = diagnostic.Severity.ToString().ToLowerInvariant(),
            Message = diagnostic.GetMessage(),
            Line = diagnostic.Location.IsInSource
                ? span.StartLinePosition.Line + 1
                : 0,
            Column = diagnostic.Location.IsInSource
                ? span.StartLinePosition.Character + 1
                : 0
        };
    }

    private IReadOnlyList<MetadataReference> GetReferences(string? zwcadDirectory)
    {
        var directory = string.IsNullOrWhiteSpace(zwcadDirectory)
            ? LocateZwcadDirectory()
            : Path.GetFullPath(zwcadDirectory);
        lock (_referenceLock)
        {
            if (!_references.TryGetValue(directory, out var references))
            {
                references = BuildReferences(directory);
                _references[directory] = references;
            }

            return references;
        }
    }

    private static IReadOnlyList<MetadataReference> BuildReferences(
        string zwcadDirectory)
    {
        var frameworkDirectory = ResolveFrameworkReferenceDirectory();
        if (frameworkDirectory == null)
        {
            throw new DirectoryNotFoundException(
                "The .NET Framework 4.8 reference directory was not found. " +
                "Set NET48_REFERENCE_DIR or place reference assemblies in ref\\net48 next to the server.");
        }

        var pluginAssembly = LocatePluginAssembly();
        var contractAssembly = Path.Combine(
            Path.GetDirectoryName(pluginAssembly)!,
            "Zwcad.ControlMcp.Contracts.dll");

        var paths = new List<string>
        {
            Path.Combine(frameworkDirectory, "mscorlib.dll"),
            Path.Combine(frameworkDirectory, "System.dll"),
            Path.Combine(frameworkDirectory, "System.Core.dll"),
            Path.Combine(frameworkDirectory, "System.Drawing.dll"),
            Path.Combine(frameworkDirectory, "System.Numerics.dll"),
            Path.Combine(frameworkDirectory, "System.Runtime.Serialization.dll"),
            Path.Combine(frameworkDirectory, "System.Xml.dll"),
            Path.Combine(frameworkDirectory, "Microsoft.CSharp.dll"),
            Path.Combine(frameworkDirectory, "System.Windows.Forms.dll"),
            Path.Combine(zwcadDirectory, "ZwManaged.dll"),
            Path.Combine(zwcadDirectory, "ZwDatabaseMgd.dll"),
            pluginAssembly,
            contractAssembly
        };

        var facadeDirectory = Path.Combine(frameworkDirectory, "Facades");
        if (Directory.Exists(facadeDirectory))
        {
            paths.AddRange(Directory.EnumerateFiles(facadeDirectory, "*.dll"));
        }

        var missing = paths.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length != 0)
        {
            throw new FileNotFoundException(
                "C# compiler references are missing: " + string.Join(", ", missing));
        }

        return paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
    }

    internal static string? ResolveFrameworkReferenceDirectory()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("NET48_REFERENCE_DIR"),
            Path.Combine(AppContext.BaseDirectory, "ref", "net48"),
            @"C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
        };
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                File.Exists(Path.Combine(candidate!, "mscorlib.dll")))
            {
                return Path.GetFullPath(candidate!);
            }
        }

        return null;
    }

    internal static string LocateZwcadDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("ZWCAD_DIR");
        if (!string.IsNullOrWhiteSpace(configured) &&
            File.Exists(Path.Combine(configured, "ZwManaged.dll")))
        {
            return configured;
        }

        var root = @"C:\Program Files\ZWSOFT";
        var detected = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root, "ZWCAD *")
                .Where(path => File.Exists(Path.Combine(path, "ZwManaged.dll")))
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
            : null;
        return detected
               ?? throw new DirectoryNotFoundException(
                   "ZWCAD was not found. Set the ZWCAD_DIR environment variable.");
    }

    internal static string LocatePluginAssembly()
    {
        var configured = Environment.GetEnvironmentVariable("ZWCAD_CONTROL_PLUGIN_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var colocated = Path.Combine(
            AppContext.BaseDirectory,
            "plugin",
            "Zwcad.ControlMcp.Plugin.dll");
        return File.Exists(colocated)
            ? colocated
            : throw new FileNotFoundException(
                "ZWCAD plugin assembly was not found. Build the full solution or set ZWCAD_CONTROL_PLUGIN_PATH.",
                colocated);
    }
}

internal sealed class CompilationOutput
{
    public CompilationOutput(
        byte[]? assembly,
        IReadOnlyList<CompilationDiagnostic> diagnostics)
    {
        Assembly = assembly;
        Diagnostics = diagnostics;
    }

    public byte[]? Assembly { get; }

    public IReadOnlyList<CompilationDiagnostic> Diagnostics { get; }

    public bool Success => Assembly != null;
}
