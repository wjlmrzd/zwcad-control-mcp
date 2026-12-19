using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace Zwcad.ControlMcp.Plugin.Tools;

internal static class TemplateTools
{
    public static Dictionary<string, object?> ImportFromTemplate(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var templatePath = args.RequireString("template_path");
        if (!File.Exists(templatePath))
        {
            throw new ToolException(
                "template_not_found",
                $"Template file not found: {templatePath}");
        }

        var requests = CollectRequests(args);
        if (requests.Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "Provide 'import' items or shorthand lists (blocks/text_styles/dim_styles/linetypes/layers).");
        }

        var database = document.Database;
        var imported = new Dictionary<string, List<string>>
        {
            ["blocks"] = new List<string>(),
            ["text_styles"] = new List<string>(),
            ["dim_styles"] = new List<string>(),
            ["linetypes"] = new List<string>(),
            ["layers"] = new List<string>()
        };
        var skipped = new List<string>();
        using (var sourceDatabase = new Database(false, true))
        {
            sourceDatabase.ReadDwgFile(templatePath, FileShare.ReadWrite, true, string.Empty);
            using (var sourceTransaction = sourceDatabase.TransactionManager.StartTransaction())
            using (var transaction = database.TransactionManager.StartTransaction())
            {
                var sourceBlockTable = (BlockTable)sourceTransaction.GetObject(
                    sourceDatabase.BlockTableId,
                    OpenMode.ForRead);
                foreach (var request in requests)
                {
                    switch (request.Type)
                    {
                        case "block":
                            ImportBlock(
                                sourceTransaction,
                                transaction,
                                sourceBlockTable,
                                database,
                                request.Name,
                                dryRun,
                                imported["blocks"],
                                skipped);
                            break;
                        case "text_style":
                            ImportSimpleRecord(
                                sourceTransaction,
                                transaction,
                                sourceDatabase.TextStyleTableId,
                                database.TextStyleTableId,
                                request.Name,
                                dryRun,
                                imported["text_styles"],
                                skipped);
                            break;
                        case "dim_style":
                            ImportSimpleRecord(
                                sourceTransaction,
                                transaction,
                                sourceDatabase.DimStyleTableId,
                                database.DimStyleTableId,
                                request.Name,
                                dryRun,
                                imported["dim_styles"],
                                skipped);
                            break;
                        case "linetype":
                            ImportSimpleRecord(
                                sourceTransaction,
                                transaction,
                                sourceDatabase.LinetypeTableId,
                                database.LinetypeTableId,
                                request.Name,
                                dryRun,
                                imported["linetypes"],
                                skipped);
                            break;
                        case "layer":
                            ImportSimpleRecord(
                                sourceTransaction,
                                transaction,
                                sourceDatabase.LayerTableId,
                                database.LayerTableId,
                                request.Name,
                                dryRun,
                                imported["layers"],
                                skipped);
                            break;
                    }
                }

                if (!dryRun)
                {
                    transaction.Commit();
                }

                sourceTransaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "import_from_template",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["template_path"] = templatePath,
            ["imported"] = imported,
            ["skipped"] = skipped
        };
    }

    private sealed class ImportRequest
    {
        public string Type { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private static List<ImportRequest> CollectRequests(JsonArgs args)
    {
        var requests = new List<ImportRequest>();
        foreach (var item in args.GetObjectList("import"))
        {
            var type = (item.GetString("type", string.Empty) ?? string.Empty).ToLowerInvariant();
            if (type == "block" || type == "text_style" || type == "dim_style" ||
                type == "linetype" || type == "layer")
            {
                requests.Add(new ImportRequest
                {
                    Type = type,
                    Name = item.RequireString("name")
                });
            }
        }

        AddShorthand(requests, args, "blocks", "block");
        AddShorthand(requests, args, "text_styles", "text_style");
        AddShorthand(requests, args, "dim_styles", "dim_style");
        AddShorthand(requests, args, "linetypes", "linetype");
        AddShorthand(requests, args, "layers", "layer");
        return requests
            .GroupBy(item => item.Type + "|" + item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static void AddShorthand(
        List<ImportRequest> requests,
        JsonArgs args,
        string key,
        string type)
    {
        foreach (var name in args.GetStringList(key))
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                requests.Add(new ImportRequest { Type = type, Name = name.Trim() });
            }
        }
    }

    private static void ImportSimpleRecord(
        Transaction sourceTransaction,
        Transaction targetTransaction,
        ObjectId sourceTableId,
        ObjectId targetTableId,
        string name,
        bool dryRun,
        List<string> imported,
        List<string> skipped)
    {
        var sourceTable = (SymbolTable)sourceTransaction.GetObject(sourceTableId, OpenMode.ForRead);
        if (!sourceTable.Has(name))
        {
            skipped.Add($"missing:{name}");
            return;
        }

        var targetTable = (SymbolTable)targetTransaction.GetObject(targetTableId, OpenMode.ForRead);
        if (targetTable.Has(name))
        {
            skipped.Add($"exists:{name}");
            return;
        }

        if (dryRun)
        {
            imported.Add(name + " (would import)");
            return;
        }

        var sourceRecord = (SymbolTableRecord)sourceTransaction.GetObject(
            sourceTable[name],
            OpenMode.ForRead);
        var copy = (SymbolTableRecord)sourceRecord.Clone();
        targetTable.UpgradeOpen();
        targetTable.Add(copy);
        targetTransaction.AddNewlyCreatedDBObject(copy, true);
        imported.Add(name);
    }

    private static void ImportBlock(
        Transaction sourceTransaction,
        Transaction targetTransaction,
        BlockTable sourceBlockTable,
        Database database,
        string name,
        bool dryRun,
        List<string> imported,
        List<string> skipped)
    {
        if (!sourceBlockTable.Has(name))
        {
            skipped.Add($"missing:{name}");
            return;
        }

        var targetBlockTable = (BlockTable)targetTransaction.GetObject(
            database.BlockTableId,
            OpenMode.ForRead);
        if (targetBlockTable.Has(name))
        {
            skipped.Add($"exists:{name}");
            return;
        }

        var sourceBlock = (BlockTableRecord)sourceTransaction.GetObject(
            sourceBlockTable[name],
            OpenMode.ForRead);
        if (sourceBlock.IsFromExternalReference)
        {
            skipped.Add($"xref:{name}");
            return;
        }

        if (dryRun)
        {
            imported.Add(name + " (would import)");
            return;
        }

        targetBlockTable.UpgradeOpen();
        var newBlock = new BlockTableRecord
        {
            Name = name,
            Origin = sourceBlock.Origin
        };
        targetBlockTable.Add(newBlock);
        targetTransaction.AddNewlyCreatedDBObject(newBlock, true);
        foreach (ObjectId entityId in sourceBlock)
        {
            var entity = sourceTransaction.GetObject(entityId, OpenMode.ForRead, false) as Entity;
            if (entity == null)
            {
                continue;
            }

            Entity copy;
            try
            {
                copy = entity.GetTransformedCopy(Matrix3d.Identity);
            }
            catch
            {
                continue;
            }

            newBlock.AppendEntity(copy);
            targetTransaction.AddNewlyCreatedDBObject(copy, true);
        }

        imported.Add(name);
    }
}