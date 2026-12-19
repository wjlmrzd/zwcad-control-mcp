using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Threading;
using Zwcad.ControlMcp.Contracts;
using Zwcad.ControlMcp.Plugin.Tools;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Runtime;
using CadApplication = ZwSoft.ZwCAD.ApplicationServices.Application;
using CadDocument = ZwSoft.ZwCAD.ApplicationServices.Document;

namespace Zwcad.ControlMcp.Plugin;

internal sealed class CadExecutionEngine
{
    private readonly string _instanceId;
    private readonly ControlConfiguration _configuration;
    private readonly DocumentRegistry _documentRegistry = new DocumentRegistry();
    private readonly SelectionRegistry _selectionRegistry;
    private readonly SelectionInspector _selectionInspector;

    public CadExecutionEngine(
        string instanceId,
        string dataDirectory,
        ControlConfiguration? configuration = null)
    {
        _instanceId = instanceId;
        _configuration = configuration ?? new ControlConfiguration();
        _selectionRegistry = new SelectionRegistry(dataDirectory);
        _selectionInspector = new SelectionInspector(dataDirectory);
    }

    public CadResponse Execute(
        CadRequest request,
        IReadOnlyList<string>? capturedPreselectionHandles = null)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(request.InstanceId) &&
            !string.Equals(
                request.InstanceId,
                _instanceId,
                StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                request,
                "wrong_instance",
                $"Request targets '{request.InstanceId}', but this instance is '{_instanceId}'.",
                stopwatch);
        }

        try
        {
            if (request.Operation == "list_documents")
            {
                var list = new DocumentListSnapshot
                {
                    Documents = _documentRegistry.List().ToList()
                };
                return CompleteWithoutDocument(
                    request,
                    WireJson.Serialize(list),
                    stopwatch);
            }

            if (request.Operation == "read_selection")
            {
                if (string.IsNullOrWhiteSpace(request.SelectionId))
                {
                    return Failure(
                        request,
                        "selection_id_required",
                        "selection_id is required.",
                        stopwatch);
                }

                var snapshot = _selectionRegistry.Read(request.SelectionId!);
                return CompleteWithoutDocument(
                    request,
                    WireJson.Serialize(snapshot),
                    stopwatch);
            }

            var documentRecord = _documentRegistry.Resolve(request.DocumentId);
            if (documentRecord == null)
            {
                return Failure(
                    request,
                    "document_not_found",
                    string.IsNullOrWhiteSpace(request.DocumentId)
                        ? "ZWCAD has no active document."
                        : $"Document '{request.DocumentId}' is not open.",
                    stopwatch);
            }

            var activeRecord = _documentRegistry.GetActive();
            if (activeRecord == null ||
                !ReferenceEquals(activeRecord.Document, documentRecord.Document))
            {
                return Failure(
                    request,
                    "document_not_active",
                    $"Activate '{documentRecord.Document.Name}' before running this operation.",
                    stopwatch,
                    documentRecord.Document.Name,
                    documentRecord.DocumentId);
            }

            SelectionResolution? selection = null;
            if (!string.IsNullOrWhiteSpace(request.SelectionId))
            {
                selection = _selectionRegistry.Resolve(
                    request.SelectionId!,
                    documentRecord);
            }

            CadResponse response;
            switch (request.Operation)
            {
                case "run_csharp":
                    response = RunCSharp(
                        request,
                        documentRecord.Document,
                        selection);
                    break;
                case "run_lisp":
                    response = RunLisp(request, selection);
                    break;
                case "save_selection":
                    response = _selectionInspector.Inspect(
                        request,
                        documentRecord,
                        _selectionRegistry,
                        capturedPreselectionHandles);
                    break;
                case "capture":
                    response = _selectionInspector.Capture(
                        request,
                        documentRecord,
                        selection);
                    break;
                case "get_runtime_info":
                    response = new CadResponse
                    {
                        RequestId = request.RequestId,
                        Status = "completed"
                    };
                    break;
                default:
                    if (IsHighLevelTool(request.Operation))
                    {
                        response = ExecuteHighLevelTool(
                            request,
                            documentRecord.Document,
                            stopwatch);
                    }
                    else
                    {
                        response = Failure(
                            request,
                            "failed",
                            $"Unknown operation '{request.Operation}'.",
                            stopwatch);
                    }

                    break;
            }

            response.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            response.Document = documentRecord.Document.Name;
            response.DocumentId = documentRecord.DocumentId;
            response.InstanceId = _instanceId;
            response.CadVersion = typeof(CadApplication).Assembly.GetName().Version?.ToString();
            response.CadInstallDirectory = System.IO.Path.GetDirectoryName(
                typeof(CadApplication).Assembly.Location);
            return response;
        }
        catch (System.Exception exception)
        {
            return Failure(
                request,
                "runtime_error",
                exception.ToString(),
                stopwatch);
        }
    }

    private static readonly HashSet<string> HighLevelTools =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "scan_sheets",
            "query_region",
            "draw_geometry_batch",
            "edit_geometry_ops",
            "create_dimensions_batch",
            "create_rich_mtext",
            "create_table",
            "clone_and_update_blocks",
            "define_or_sync_block",
            "layout_blocks_along_curve",
            "import_from_template"
        };

    private static readonly ConcurrentDictionary<string, Type> ScriptTypeCache =
        new ConcurrentDictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

    private static bool IsHighLevelTool(string? operation) =>
        !string.IsNullOrWhiteSpace(operation) && HighLevelTools.Contains(operation!);

    /// <summary>
    /// Phase 2 high-level tools. Read tools open a read-only transaction and
    /// never commit; write tools route through ToolContext (read_only switch,
    /// protected_layers guard) and run inside one transaction so a single
    /// Undo reverts the whole batch. Each tool is dispatched inside one
    /// ZWMCPDISPATCH command invocation by PluginEntry.
    /// </summary>
    private CadResponse ExecuteHighLevelTool(
        CadRequest request,
        CadDocument document,
        Stopwatch stopwatch)
    {
        try
        {
            var args = JsonArgs.Parse(request.ArgumentsJson);
            var context = new ToolContext(_configuration);
            var database = document.Database;
            Dictionary<string, object?> result;
            switch (request.Operation)
            {
                case "scan_sheets":
                {
                    using var transaction = database.TransactionManager.StartTransaction();
                    result = SheetScanner.Scan(document, transaction, args);
                    break;
                }
                case "query_region":
                {
                    using var transaction = database.TransactionManager.StartTransaction();
                    result = RegionQuery.Query(document, transaction, args);
                    break;
                }
                case "draw_geometry_batch":
                    result = DrawingTools.DrawGeometryBatch(document, args, context);
                    break;
                case "edit_geometry_ops":
                    result = DrawingTools.EditGeometryOps(document, args, context);
                    break;
                case "create_dimensions_batch":
                    result = AnnotationTools.CreateDimensionsBatch(document, args, context);
                    break;
                case "create_rich_mtext":
                    result = AnnotationTools.CreateRichMText(document, args, context);
                    break;
                case "create_table":
                    result = AnnotationTools.CreateTable(document, args, context);
                    break;
                case "clone_and_update_blocks":
                    result = BlockTools.CloneAndUpdateBlocks(document, args, context);
                    break;
                case "define_or_sync_block":
                    result = BlockTools.DefineOrSyncBlock(document, args, context);
                    break;
                case "layout_blocks_along_curve":
                    result = BlockTools.LayoutBlocksAlongCurve(document, args, context);
                    break;
                case "import_from_template":
                    result = TemplateTools.ImportFromTemplate(document, args, context);
                    break;
                default:
                    return Failure(
                        request,
                        "failed",
                        $"Unknown operation '{request.Operation}'.",
                        stopwatch);
            }

            return new CadResponse
            {
                RequestId = request.RequestId,
                Status = "completed",
                ResultJson = RuntimeJsonWriter.Serialize(result)
            };
        }
        catch (ToolException exception)
        {
            return Failure(request, exception.Status, exception.Message, stopwatch);
        }
        catch (System.Exception exception)
        {
            return Failure(request, "runtime_error", exception.ToString(), stopwatch);
        }
    }

    private static CadResponse RunCSharp(
        CadRequest request,
        ZwSoft.ZwCAD.ApplicationServices.Document document,
        SelectionResolution? selection)
    {
        if (string.IsNullOrWhiteSpace(request.AssemblyBase64))
        {
            throw new InvalidOperationException("The compiled C# assembly is missing.");
        }

        var assemblyBytes = Convert.FromBase64String(request.AssemblyBase64);
        var symbolsBytes = string.IsNullOrWhiteSpace(request.SymbolsBase64)
            ? null
            : Convert.FromBase64String(request.SymbolsBase64);

        const string generatedTypeName =
            "Zwcad.ControlMcp.Generated.SubmittedScript";
        var cacheKey = Convert.ToBase64String(SHA256.Create().ComputeHash(assemblyBytes));
        if (!ScriptTypeCache.TryGetValue(cacheKey, out var scriptType))
        {
            var assembly = symbolsBytes == null
                ? Assembly.Load(assemblyBytes)
                : Assembly.Load(assemblyBytes, symbolsBytes);
            scriptType = assembly.GetType(
                generatedTypeName,
                throwOnError: false,
                ignoreCase: false);
            if (scriptType == null)
            {
                throw new InvalidOperationException(
                    $"Compiled assembly does not contain '{generatedTypeName}'.");
            }

            if (scriptType.IsAbstract ||
                !typeof(IZwcadScript).IsAssignableFrom(scriptType))
            {
                throw new InvalidOperationException(
                    $"'{generatedTypeName}' does not implement IZwcadScript.");
            }

            ScriptTypeCache[cacheKey] = scriptType;
        }

        var script = (IZwcadScript)Activator.CreateInstance(scriptType);
        var output = new List<string>();
        var selectionContext = new ZwcadSelectionContext(
            selection?.Record.SelectionId,
            selection?.ObjectIds ?? Array.Empty<ObjectId>(),
            selection?.MissingHandles ?? Array.Empty<string>());
        var context = new ZwcadScriptContext(
            document,
            CancellationToken.None,
            output,
            selectionContext);
        var value = script.Execute(context);

        return new CadResponse
        {
            RequestId = request.RequestId,
            Status = "completed",
            ResultJson = ValueSnapshot.Serialize(value),
            Output = output
        };
    }

    private static CadResponse RunLisp(
        CadRequest request,
        SelectionResolution? selection)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new InvalidOperationException("LISP code is empty.");
        }

        var selectionSetup = BuildLispSelectionSetup(selection);
        var wrappedCode = "(progn " + selectionSetup + request.Code + "\n)";
        var status = ZcedEvaluateLisp(wrappedCode, out var resultPointer);
        // ZWCAD 2026 returns 5000 after evaluating the expression, while
        // ObjectARX-compatible hosts commonly return RTNORM (5100).
        if (status != 5000 && status != 5100)
        {
            throw new InvalidOperationException(
                $"zcedEvaluateLisp failed with status {status}.");
        }

        var snapshot = new LispResultSnapshot();
        if (resultPointer != IntPtr.Zero)
        {
            using var result = ResultBuffer.Create(resultPointer, true);
            foreach (var item in result.AsArray())
            {
                snapshot.Values.Add(new LispValueSnapshot
                {
                    TypeCode = item.TypeCode,
                    Type = ((LispDataType)item.TypeCode).ToString(),
                    Value = ValueSnapshot.ToInvariantString(item.Value)
                });
            }
        }

        return new CadResponse
        {
            RequestId = request.RequestId,
            Status = "completed",
            ResultJson = WireJson.Serialize(snapshot)
        };
    }

    private static string BuildLispSelectionSetup(SelectionResolution? selection)
    {
        var setup = new System.Text.StringBuilder(
            "(setq *zwmcp-selection* (ssadd))\n");
        if (selection == null)
        {
            return setup.ToString();
        }

        foreach (var handle in selection.Record.Handles)
        {
            setup.Append("(if (handent \"")
                .Append(handle)
                .Append("\") (ssadd (handent \"")
                .Append(handle)
                .Append("\") *zwmcp-selection*))\n");
        }

        return setup.ToString();
    }

    [DllImport(
        "ZWCAD.exe",
        EntryPoint = "zcedEvaluateLisp",
        CharSet = CharSet.Unicode,
        CallingConvention = CallingConvention.Cdecl)]
    private static extern int ZcedEvaluateLisp(
        [MarshalAs(UnmanagedType.LPWStr)] string expression,
        out IntPtr result);

    private CadResponse CompleteWithoutDocument(
        CadRequest request,
        string resultJson,
        Stopwatch stopwatch) =>
        new CadResponse
        {
            RequestId = request.RequestId,
            Status = "completed",
            ResultJson = resultJson,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            InstanceId = _instanceId,
            CadVersion = typeof(CadApplication).Assembly.GetName().Version?.ToString(),
            CadInstallDirectory = System.IO.Path.GetDirectoryName(
                typeof(CadApplication).Assembly.Location)
        };

    private CadResponse Failure(
        CadRequest request,
        string status,
        string message,
        Stopwatch stopwatch,
        string? document = null,
        string? documentId = null) =>
        new CadResponse
        {
            RequestId = request.RequestId,
            Status = status,
            Message = message,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            Document = document,
            DocumentId = documentId ?? request.DocumentId,
            InstanceId = _instanceId
        };
}

[DataContract]
internal sealed class LispResultSnapshot
{
    [DataMember(Name = "kind", Order = 1)]
    public string Kind { get; set; } = "lisp_result";

    [DataMember(Name = "values", Order = 2)]
    public List<LispValueSnapshot> Values { get; set; } = new List<LispValueSnapshot>();
}

[DataContract]
internal sealed class LispValueSnapshot
{
    [DataMember(Name = "type_code", Order = 1)]
    public int TypeCode { get; set; }

    [DataMember(Name = "type", Order = 2)]
    public string Type { get; set; } = string.Empty;

    [DataMember(Name = "value", Order = 3)]
    public string? Value { get; set; }
}

internal static class ValueSnapshot
{
    public static string Serialize(object? value) => RuntimeJsonWriter.Serialize(value);

    public static string? ToInvariantString(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return value.ToString();
        }
    }
}
