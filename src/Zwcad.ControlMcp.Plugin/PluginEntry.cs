using System;
using System.Collections.Concurrent;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Zwcad.ControlMcp.Contracts;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using CadApplication = ZwSoft.ZwCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(Zwcad.ControlMcp.Plugin.PluginEntry))]
[assembly: CommandClass(typeof(Zwcad.ControlMcp.Plugin.PluginEntry))]

namespace Zwcad.ControlMcp.Plugin;

public sealed class PluginEntry : IExtensionApplication
{
    private const int DispatchWatchdogMilliseconds = 3000;
    private static PluginEntry? _current;
    private readonly ConcurrentQueue<CadWorkItem> _queue =
        new ConcurrentQueue<CadWorkItem>();
    private readonly ConcurrentDictionary<Document, string[]> _lastPreselection =
        new ConcurrentDictionary<Document, string[]>();
    private readonly ConcurrentDictionary<Document, bool> _attachedDocuments =
        new ConcurrentDictionary<Document, bool>();
    private CadExecutionEngine? _executionEngine;
    private InstanceRegistrationHost? _instanceRegistration;
    private PipeHost? _pipeHost;
    private System.Windows.Forms.Control? _uiInvoker;
    private System.Threading.Timer? _watchdogTimer;
    private int _dispatchPending;
    private long _dispatchPendingSinceTicks;
    private bool _terminated;

    public void Initialize()
    {
        // The plugin can be discovered automatically by ZWCAD and can also be
        // loaded by zwcad cat.  Both paths may invoke Initialize in the same
        // process; only one pipe host and one CAD queue may exist.
        if (_current != null)
        {
            return;
        }

        AppDomain.CurrentDomain.AssemblyResolve += ResolveLoadedAssembly;
        _current = this;
        var pluginDirectory = Path.GetDirectoryName(
            typeof(PluginEntry).Assembly.Location)
            ?? AppDomain.CurrentDomain.BaseDirectory;
        var dataDirectory = ControlStorage.GetDataDirectory(pluginDirectory);
        ControlStorage.EnsureDirectories(dataDirectory);
        PluginLog.Initialize(dataDirectory);
        _instanceRegistration = new InstanceRegistrationHost(dataDirectory);
        _executionEngine = new CadExecutionEngine(
            _instanceRegistration.InstanceId,
            dataDirectory,
            ControlStorage.LoadConfiguration(pluginDirectory));

        // A hidden WinForms control gives the plugin a message-loop-bound
        // handle on the CAD UI thread so pipe callbacks can wake the main
        // thread even when ZWCAD is minimized or in the background.
        try
        {
            _uiInvoker = new System.Windows.Forms.Control();
            _uiInvoker.CreateControl();
            var handle = _uiInvoker.Handle;
            GC.KeepAlive(handle);
        }
        catch (System.Exception exception)
        {
            PluginLog.Write("Failed to create UI invoker control: " + exception);
            _uiInvoker = null;
        }

        CadApplication.Idle += OnCadIdle;
        var documentManager = CadApplication.DocumentManager;
        documentManager.DocumentCreated += OnDocumentCreated;
        documentManager.DocumentBecameCurrent += OnDocumentBecameCurrent;
        documentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
        foreach (Document document in documentManager)
        {
            AttachDocument(document);
        }

        _watchdogTimer = new System.Threading.Timer(
            _ => PostDispatchWatchdogCheck(),
            null,
            1000,
            1000);
        _pipeHost = new PipeHost(_instanceRegistration.PipeName, Enqueue);
        _pipeHost.Start();
        PluginLog.Write("Plugin initialized; named-pipe listener is starting.");
    }

    public void Terminate()
    {
        if (!ReferenceEquals(_current, this))
        {
            return;
        }

        _terminated = true;
        AppDomain.CurrentDomain.AssemblyResolve -= ResolveLoadedAssembly;
        CadApplication.Idle -= OnCadIdle;
        var documentManager = CadApplication.DocumentManager;
        documentManager.DocumentCreated -= OnDocumentCreated;
        documentManager.DocumentBecameCurrent -= OnDocumentBecameCurrent;
        documentManager.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
        foreach (var document in _attachedDocuments.Keys.ToArray())
        {
            DetachDocument(document);
        }

        _watchdogTimer?.Dispose();
        _watchdogTimer = null;
        try
        {
            _uiInvoker?.Dispose();
        }
        catch
        {
            // UI thread may already be tearing down.
        }

        _uiInvoker = null;
        _pipeHost?.Dispose();
        _pipeHost = null;
        _instanceRegistration?.Dispose();
        _instanceRegistration = null;
        _executionEngine = null;
        _current = null;
        PluginLog.Write("Plugin terminated.");

        while (_queue.TryDequeue(out var item))
        {
            item.Completion.TrySetResult(new CadResponse
            {
                RequestId = item.Request.RequestId,
                Status = "cad_unavailable",
                Message = "ZWCAD is shutting down."
            });
        }
    }

    private static Assembly? ResolveLoadedAssembly(
        object sender,
        ResolveEventArgs arguments)
    {
        var requestedName = new AssemblyName(arguments.Name).Name;
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            return null;
        }

        return AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(assembly =>
                string.Equals(
                    assembly.GetName().Name,
                    requestedName,
                    StringComparison.OrdinalIgnoreCase));
    }

    [CommandMethod("ZWMCPSTATUS", CommandFlags.Session)]
    public static void ShowStatus()
    {
        var current = _current;
        var editor = CadApplication.DocumentManager.MdiActiveDocument?.Editor;
        editor?.WriteMessage(
            $"\n[ZWCAD Control MCP] 监听状态：{(current == null || current._terminated ? "已停止" : "运行中")}，等待请求：{current?._queue.Count ?? 0}。");
    }

    [CommandMethod("ZWMCPDISPATCH", CommandFlags.NoHistory)]
    public static void DispatchQueuedRequest()
    {
        _current?.ExecuteNextInCommandContext();
    }

    private void Enqueue(CadWorkItem workItem)
    {
        if (_terminated)
        {
            workItem.Completion.TrySetResult(new CadResponse
            {
                RequestId = workItem.Request.RequestId,
                Status = "cad_unavailable",
                Message = "ZWCAD Control MCP plugin is not running."
            });
            return;
        }

        _queue.Enqueue(workItem);
        PluginLog.Write(
            $"Request {workItem.Request.RequestId} enqueued: {workItem.Request.Operation}.");
        WakeUiThread();
    }

    private void WakeUiThread()
    {
        var invoker = _uiInvoker;
        if (invoker == null || !invoker.IsHandleCreated)
        {
            return;
        }

        try
        {
            invoker.BeginInvoke(new Action(() =>
            {
                try
                {
                    OnCadIdle(this, EventArgs.Empty);
                }
                catch (System.Exception exception)
                {
                    PluginLog.Write(
                        "Failed to dispatch from UI invoker: " + exception);
                }
            }));
        }
        catch (System.Exception exception)
        {
            PluginLog.Write("Failed to wake the UI thread: " + exception.Message);
        }
    }

    private void AttachDocument(Document? document)
    {
        if (document == null)
        {
            return;
        }

        if (!_attachedDocuments.TryAdd(document, true))
        {
            return;
        }

        document.ImpliedSelectionChanged += OnImpliedSelectionChanged;
        PluginLog.Write($"Attached ImpliedSelectionChanged to document '{document.Name}'.");
    }

    private void DetachDocument(Document? document)
    {
        if (document == null)
        {
            return;
        }

        if (_attachedDocuments.TryRemove(document, out _))
        {
            try
            {
                document.ImpliedSelectionChanged -= OnImpliedSelectionChanged;
            }
            catch
            {
                // Document may already be closing.
            }
        }

        _lastPreselection.TryRemove(document, out _);
    }

    private void OnDocumentCreated(object sender, DocumentCollectionEventArgs e)
    {
        AttachDocument(e.Document);
    }

    private void OnDocumentBecameCurrent(object sender, DocumentCollectionEventArgs e)
    {
        AttachDocument(e.Document);
    }

    private void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
    {
        DetachDocument(e.Document);
    }

    private void OnImpliedSelectionChanged(
        object sender,
        EventArgs eventArgs)
    {
        if (!(sender is Document document))
        {
            return;
        }

        try
        {
            var selection = document.Editor.SelectImplied();
            string[] handles = Array.Empty<string>();
            if (selection.Status == PromptStatus.OK &&
                selection.Value != null)
            {
                handles = selection.Value
                    .GetObjectIds()
                    .Select(item => item.Handle.ToString())
                    .ToArray();
            }

            if (handles.Length == 0)
            {
                _lastPreselection.TryRemove(document, out _);
                PluginLog.Write(
                    "Cleared cached preselection (selection is empty or cancelled).");
            }
            else
            {
                _lastPreselection[document] = handles;
                PluginLog.Write(
                    $"Cached {handles.Length} preselected entities from " +
                    "ImpliedSelectionChanged.");
            }
        }
        catch (System.Exception exception)
        {
            PluginLog.Write(
                "Failed to cache implied selection: " + exception.Message);
        }
    }

    private void OnCadIdle(object sender, EventArgs eventArgs)
    {
        if (_terminated || _queue.IsEmpty)
        {
            return;
        }

        try
        {
            CheckDispatchWatchdog();
            if (!_queue.IsEmpty)
            {
                QueueCadCommand();
            }
        }
        catch (System.Exception exception)
        {
            PluginLog.Write("Failed to dispatch from ZWCAD Idle: " + exception);
        }
    }

    private void PostDispatchWatchdogCheck()
    {
        if (_terminated || Volatile.Read(ref _dispatchPending) != 1)
        {
            return;
        }

        var invoker = _uiInvoker;
        if (invoker == null || !invoker.IsHandleCreated)
        {
            return;
        }

        try
        {
            invoker.BeginInvoke(new Action(() =>
            {
                try
                {
                    CheckDispatchWatchdog();
                    if (!_terminated && !_queue.IsEmpty &&
                        Volatile.Read(ref _dispatchPending) == 0)
                    {
                        QueueCadCommand();
                    }
                }
                catch (System.Exception exception)
                {
                    PluginLog.Write("Watchdog check failed: " + exception.Message);
                }
            }));
        }
        catch
        {
            // UI thread is shutting down.
        }
    }

    private void CheckDispatchWatchdog()
    {
        if (Volatile.Read(ref _dispatchPending) != 1)
        {
            return;
        }

        var since = Interlocked.Read(ref _dispatchPendingSinceTicks);
        if (since == 0)
        {
            return;
        }

        var elapsedTicks = DateTime.UtcNow.Ticks - since;
        if (elapsedTicks < TimeSpan.TicksPerMillisecond * DispatchWatchdogMilliseconds)
        {
            return;
        }

        PluginLog.Write(
            $"Dispatch watchdog fired after {elapsedTicks / TimeSpan.TicksPerMillisecond} ms; " +
            "releasing the dispatch lock.");
        FailNext(
            "ZWCAD did not execute the queued command within 3 seconds; " +
            "the dispatch watchdog released the lock.");
    }

    private void QueueCadCommand()
    {
        if (_terminated ||
            Interlocked.CompareExchange(ref _dispatchPending, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _dispatchPendingSinceTicks, DateTime.UtcNow.Ticks);
        if (_queue.IsEmpty)
        {
            Interlocked.Exchange(ref _dispatchPending, 0);
            Interlocked.Exchange(ref _dispatchPendingSinceTicks, 0);
            return;
        }

        var document = CadApplication.DocumentManager.MdiActiveDocument;
        if (document == null)
        {
            FailNext("ZWCAD has no active document.");
            return;
        }

        try
        {
            if (_queue.TryPeek(out var workItem) &&
                string.Equals(
                    workItem.Request.Operation,
                    "save_selection",
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    workItem.Request.SelectionMode,
                    "preselection",
                    StringComparison.OrdinalIgnoreCase))
            {
                if (!_lastPreselection.TryGetValue(
                        document,
                        out var cachedHandles))
                {
                    var implied = document.Editor.SelectImplied();
                    cachedHandles = implied.Status == PromptStatus.OK &&
                                    implied.Value != null
                        ? implied.Value
                            .GetObjectIds()
                            .Select(item => item.Handle.ToString())
                            .ToArray()
                        : Array.Empty<string>();
                }

                workItem.CapturedPreselectionHandles = cachedHandles;
                PluginLog.Write(
                    $"Captured {workItem.CapturedPreselectionHandles.Count} " +
                    "preselected entities before dispatch.");
            }

            PluginLog.Write("Queueing ZWMCPDISPATCH in the ZWCAD command stream.");
            document.SendStringToExecute(
                "ZWMCPDISPATCH\n",
                false,
                false,
                false);
        }
        catch (System.Exception exception)
        {
            PluginLog.Write("Failed to queue ZWMCPDISPATCH: " + exception);
            FailNext(exception.ToString());
        }
    }

    private void ExecuteNextInCommandContext()
    {
        if (!_queue.TryDequeue(out var workItem))
        {
            Interlocked.Exchange(ref _dispatchPending, 0);
            Interlocked.Exchange(ref _dispatchPendingSinceTicks, 0);
            return;
        }

        PluginLog.Write(
            $"Executing request {workItem.Request.RequestId}: {workItem.Request.Operation}.");
        try
        {
            var response = _executionEngine?.Execute(
                               workItem.Request,
                               workItem.CapturedPreselectionHandles)
                           ?? new CadResponse
                           {
                               RequestId = workItem.Request.RequestId,
                               Status = "cad_unavailable",
                               Message = "ZWCAD Control MCP is not initialized."
                           };
            workItem.Completion.TrySetResult(response);
            PluginLog.Write(
                $"Request {workItem.Request.RequestId} completed with {response.Status}.");
        }
        catch (System.Exception exception)
        {
            workItem.Completion.TrySetResult(new CadResponse
            {
                RequestId = workItem.Request.RequestId,
                Status = "runtime_error",
                Message = exception.ToString()
            });
            PluginLog.Write(
                $"Request {workItem.Request.RequestId} failed: {exception}");
        }
        finally
        {
            Interlocked.Exchange(ref _dispatchPending, 0);
            Interlocked.Exchange(ref _dispatchPendingSinceTicks, 0);
            if (!_terminated && !_queue.IsEmpty)
            {
                // Process the next queued request without waiting for Idle.
                try
                {
                    QueueCadCommand();
                }
                catch (System.Exception exception)
                {
                    PluginLog.Write("Failed to queue next request: " + exception.Message);
                }
            }
        }
    }

    private void FailNext(string message)
    {
        if (_queue.TryDequeue(out var workItem))
        {
            workItem.Completion.TrySetResult(new CadResponse
            {
                RequestId = workItem.Request.RequestId,
                Status = "cad_unavailable",
                Message = message
            });
        }

        Interlocked.Exchange(ref _dispatchPending, 0);
        Interlocked.Exchange(ref _dispatchPendingSinceTicks, 0);
    }
}