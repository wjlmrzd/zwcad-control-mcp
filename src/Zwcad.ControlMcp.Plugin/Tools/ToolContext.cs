using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Zwcad.ControlMcp.Contracts;
using ZwSoft.ZwCAD.Colors;
using ZwSoft.ZwCAD.DatabaseServices;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// Shared write-tool guardrails: read-only switch, protected-layer matching
/// (supports literal names and * / ? wildcards) and layer auto-creation.
/// </summary>
internal sealed class ToolContext
{
    private readonly List<Regex> _protectedPatterns;

    public ToolContext(ControlConfiguration? configuration)
    {
        Configuration = configuration ?? new ControlConfiguration();
        _protectedPatterns = BuildPatterns(Configuration.ProtectedLayers);
    }

    public ControlConfiguration Configuration { get; }

    public bool ReadOnly => Configuration.ReadOnly;

    public bool IsProtected(string? layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return false;
        }

        return _protectedPatterns.Any(pattern => pattern.IsMatch(layerName!));
    }

    public void RequireWritable()
    {
        if (ReadOnly)
        {
            throw new ToolException(
                "read_only",
                "zwcad-control-mcp.json has read_only=true; write tools are disabled.");
        }
    }

    public void EnsureLayerWritable(string? layerName)
    {
        RequireWritable();
        if (IsProtected(layerName))
        {
            throw new ToolException(
                "protected_layer",
                $"Layer '{layerName}' is protected by protected_layers; modifying or deleting its entities is blocked.");
        }
    }

    public void EnsureEntityWritable(Entity entity)
    {
        EnsureLayerWritable(entity.Layer);
    }

    public void EnsureLayer(
        Database database,
        Transaction transaction,
        string layerName,
        int? colorIndex = null,
        string? linetype = null,
        int? lineweight = null)
    {
        if (string.IsNullOrWhiteSpace(layerName))
        {
            throw new ToolException("invalid_arguments", "layer must not be empty.");
        }

        EnsureLayerWritable(layerName);
        var layerTable = (LayerTable)transaction.GetObject(
            database.LayerTableId,
            OpenMode.ForRead);
        if (!layerTable.Has(layerName))
        {
            layerTable.UpgradeOpen();
            var record = new LayerTableRecord { Name = layerName };
            if (colorIndex.HasValue)
            {
                record.Color = Color.FromColorIndex(
                    ColorMethod.ByAci,
                    (short)Math.Max(1, Math.Min(255, colorIndex.Value)));
            }

            if (!string.IsNullOrWhiteSpace(linetype))
            {
                var linetypeTable = (LinetypeTable)transaction.GetObject(
                    database.LinetypeTableId,
                    OpenMode.ForRead);
                if (!linetypeTable.Has(linetype!))
                {
                    throw new ToolException(
                        "linetype_missing",
                        $"Linetype '{linetype}' does not exist in the drawing.");
                }

                record.LinetypeObjectId = linetypeTable[linetype!];
            }

            if (lineweight.HasValue)
            {
                record.LineWeight = (LineWeight)lineweight.Value;
            }

            layerTable.Add(record);
            transaction.AddNewlyCreatedDBObject(record, true);
        }
    }

    public static ObjectId ResolveHandle(
        Database database,
        string handleText)
    {
        if (string.IsNullOrWhiteSpace(handleText))
        {
            throw new ToolException("invalid_arguments", "handle must not be empty.");
        }

        long raw;
        try
        {
            raw = long.Parse(
                handleText.Trim(),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture);
        }
        catch
        {
            throw new ToolException(
                "invalid_handle",
                $"'{handleText}' is not a valid hexadecimal handle.");
        }

        var objectId = database.GetObjectId(false, new Handle(raw), 0);
        if (objectId.IsNull || objectId.IsErased)
        {
            throw new ToolException(
                "entity_not_found",
                $"Entity with handle '{handleText}' was not found or has been erased.");
        }

        return objectId;
    }

    public static BlockTableRecord GetModelSpace(
        Database database,
        Transaction transaction) =>
        (BlockTableRecord)transaction.GetObject(
            database.CurrentSpaceId,
            OpenMode.ForWrite);

    private static List<Regex> BuildPatterns(List<string>? patterns)
    {
        var result = new List<Regex>();
        if (patterns == null)
        {
            return result;
        }

        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var escaped = Regex.Escape(pattern!)
                .Replace("\\*", ".*")
                .Replace("\\?", ".");
            result.Add(new Regex(
                "^" + escaped + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }

        return result;
    }
}