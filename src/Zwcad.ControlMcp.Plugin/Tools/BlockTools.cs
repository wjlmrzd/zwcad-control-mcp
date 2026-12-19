using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// clone_and_update_blocks, define_or_sync_block and
/// layout_blocks_along_curve. Attribute references are always rebuilt from
/// the block definition's AttributeDefinitions and SetAttributeFromBlock so
/// no attribute is lost (avoids the raw Entity.Clone() trap).
/// </summary>
internal static class BlockTools
{
    public static Dictionary<string, object?> CloneAndUpdateBlocks(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var sourceHandle = args.RequireString("source_handle");
        var database = document.Database;

        var targets = args.GetObjectList("targets");
        if (targets.Count == 0)
        {
            var positions = args.GetPointList("positions");
            foreach (var position in positions)
            {
                var target = JsonArgs.Parse("{}");
                var item = new Dictionary<string, object?>
                {
                    ["position"] = position
                };
                targets.Add(JsonArgs.FromDictionary(item));
            }
        }

        if (targets.Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "Provide 'targets' (objects with position/attributes) or 'positions'.");
        }

        var created = new List<Dictionary<string, object?>>();
        using (var transaction = database.TransactionManager.StartTransaction())
        {
            var sourceId = ToolContext.ResolveHandle(database, sourceHandle);
            var source = transaction.GetObject(sourceId, OpenMode.ForRead, false) as BlockReference;
            if (source == null)
            {
                throw new ToolException(
                    "invalid_handle",
                    $"Handle '{sourceHandle}' is not a block reference.");
            }

            context.EnsureEntityWritable(source);
            var blockDef = (BlockTableRecord)transaction.GetObject(
                source.BlockTableRecord,
                OpenMode.ForRead);
            var defaultAttributes = ReadAttributeValues(source, transaction);
            var space = (BlockTableRecord)transaction.GetObject(
                database.CurrentSpaceId,
                OpenMode.ForWrite);

            foreach (var target in targets)
            {
                var layer = target.GetString("layer", source.Layer) ?? source.Layer;
                context.EnsureLayerWritable(layer);
                var position = DrawingTools.ToPoint3d(target.RequirePoint("position"));
                if (dryRun)
                {
                    created.Add(new Dictionary<string, object?>
                    {
                        ["block_name"] = blockDef.Name,
                        ["position"] = new[] { position.X, position.Y, position.Z },
                        ["layer"] = layer,
                        ["status"] = "would_create"
                    });
                    continue;
                }

                context.EnsureLayer(database, transaction, layer);
                var attributes = new Dictionary<string, string>(
                    defaultAttributes,
                    StringComparer.OrdinalIgnoreCase);
                var overrides = target.GetStringMap("attributes");
                if (overrides != null)
                {
                    foreach (var pair in overrides)
                    {
                        attributes[pair.Key] =
                            Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? string.Empty;
                    }
                }

                var reference = CreateReference(
                    database,
                    transaction,
                    space,
                    blockDef,
                    position,
                    target.GetDouble("rotation_deg", 0) * Math.PI / 180.0,
                    target.GetDouble("scale", 1.0),
                    layer,
                    attributes);
                created.Add(new Dictionary<string, object?>
                {
                    ["handle"] = reference.Handle.ToString(),
                    ["block_name"] = blockDef.Name,
                    ["layer"] = layer
                });
            }

            if (!dryRun)
            {
                transaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "clone_and_update_blocks",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["count"] = created.Count,
            ["created"] = created
        };
    }

    public static Dictionary<string, object?> DefineOrSyncBlock(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var action = (args.GetString("action", "create") ?? "create").ToLowerInvariant();
        if (action != "create" && action != "sync" && action != "create_and_sync")
        {
            throw new ToolException(
                "invalid_arguments",
                "'action' must be 'create', 'sync' or 'create_and_sync'.");
        }

        var blockName = args.RequireString("block_name");
        var database = document.Database;
        var summary = new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "define_or_sync_block",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["block_name"] = blockName
        };

        using (var transaction = database.TransactionManager.StartTransaction())
        {
            var blockTable = (BlockTable)transaction.GetObject(
                database.BlockTableId,
                OpenMode.ForRead);
            var exists = blockTable.Has(blockName);

            if (action == "sync" && !exists)
            {
                throw new ToolException(
                    "block_not_found",
                    $"Block '{blockName}' does not exist.");
            }

            if (action != "sync" && !exists)
            {
                if (dryRun)
                {
                    summary["action"] = "create";
                    summary["status"] = "completed";
                    summary["would_create_block"] = true;
                    return summary;
                }

                blockTable.UpgradeOpen();
                var newRecord = new BlockTableRecord
                {
                    Name = blockName,
                    Origin = DrawingTools.ToPoint3d(args.GetPoint("base_point") ?? new[] { 0.0, 0.0 })
                };
                blockTable.Add(newRecord);
                transaction.AddNewlyCreatedDBObject(newRecord, true);
                context.EnsureLayer(database, transaction, "0");
                AddAttributeDefinitions(database, transaction, newRecord, args.GetObjectList("attribute_definitions"));
                var entities = args.GetObjectList("entities");
                foreach (var item in entities)
                {
                    var entity = DrawingTools.BuildEntity(database, transaction, item, context);
                    newRecord.AppendEntity(entity);
                    transaction.AddNewlyCreatedDBObject(entity, true);
                }

                var collected = args.GetStringList("collect_handles");
                var basePoint = newRecord.Origin;
                foreach (var handle in collected)
                {
                    var sourceId = ToolContext.ResolveHandle(database, handle);
                    var source = transaction.GetObject(sourceId, OpenMode.ForWrite, false) as Entity;
                    if (source == null)
                    {
                        continue;
                    }

                    context.EnsureEntityWritable(source);
                    var copy = source.GetTransformedCopy(Matrix3d.Displacement(
                        new Vector3d(-basePoint.X, -basePoint.Y, -basePoint.Z)));
                    newRecord.AppendEntity(copy);
                    transaction.AddNewlyCreatedDBObject(copy, true);
                    if (args.GetBool("erase_sources", true))
                    {
                        source.Erase();
                    }
                }

                var inserts = args.GetObjectList("insert");
                if (inserts.Count == 0)
                {
                    inserts = new List<JsonArgs>
                    {
                        JsonArgs.FromDictionary(new Dictionary<string, object?>
                        {
                            ["position"] = new[]
                            {
                                basePoint.X + (args.GetPoint("insert_base_point")?[0] ?? 0),
                                basePoint.Y + (args.GetPoint("insert_base_point")?[1] ?? 0)
                            }
                        })
                    };
                }

                var modelSpace = (BlockTableRecord)transaction.GetObject(
                    database.CurrentSpaceId,
                    OpenMode.ForWrite);
                var insertedHandles = new List<Dictionary<string, object?>>();
                foreach (var insert in inserts)
                {
                    var layer = insert.GetString("layer", "0") ?? "0";
                    context.EnsureLayer(database, transaction, layer);
                    var attributeValues = ToStringDictionary(insert.GetStringMap("attributes"));
                    var reference = CreateReference(
                        database,
                        transaction,
                        modelSpace,
                        newRecord,
                        DrawingTools.ToPoint3d(insert.RequirePoint("position")),
                        insert.GetDouble("rotation_deg", 0) * Math.PI / 180.0,
                        insert.GetDouble("scale", 1.0),
                        layer,
                        attributeValues);
                    insertedHandles.Add(new Dictionary<string, object?>
                    {
                        ["handle"] = reference.Handle.ToString(),
                        ["layer"] = layer
                    });
                }

                summary["action"] = "create";
                summary["attribute_definition_count"] =
                    args.GetObjectList("attribute_definitions").Count;
                summary["entity_count"] = entities.Count;
                summary["inserted"] = insertedHandles;
            }
            else if (action == "create_and_sync" || action == "sync")
            {
                if (dryRun)
                {
                    summary["action"] = "sync";
                    summary["would_sync"] = true;
                    return summary;
                }

                var record = (BlockTableRecord)transaction.GetObject(
                    blockTable[blockName],
                    OpenMode.ForRead);
                var definitions = ReadAttributeDefinitions(record, transaction);
                var synced = SyncBlockReferences(transaction, record, definitions, context);
                summary["action"] = "sync";
                summary["synced_references"] = synced;
            }

            if (!dryRun)
            {
                transaction.Commit();
            }
        }

        return summary;
    }

    public static Dictionary<string, object?> LayoutBlocksAlongCurve(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var curveHandle = args.RequireString("curve_handle");
        var blockName = args.RequireString("block_name");
        var spacing = args.GetDouble("spacing");
        if (spacing <= 0)
        {
            throw new ToolException("invalid_arguments", "'spacing' must be positive.");
        }

        var offsetDistance = args.GetDouble("offset", 0);
        var mode = (args.GetString("mode", "single") ?? "single").ToLowerInvariant();
        if (mode != "single" && mode != "both" && mode != "staggered")
        {
            throw new ToolException(
                "invalid_arguments",
                "'mode' must be 'single', 'both' or 'staggered'.");
        }

        var side = args.GetInt("side", 1) >= 0 ? 1 : -1;
        var startDistance = args.GetDouble("start_distance", 0);
        var endDistance = args.GetNullableDouble("end_distance");
        var startNumber = args.GetInt("start_number", 1);
        var numberTag = args.GetString("number_tag");
        var prefix = args.GetString("prefix", string.Empty) ?? string.Empty;
        var suffix = args.GetString("suffix", string.Empty) ?? string.Empty;
        var template = ToStringDictionary(args.GetStringMap("attributes")) ??
                       new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var alignRotation = args.GetBool("align_rotation", true);
        var scale = args.GetDouble("scale", 1.0);
        var layerOverride = args.GetString("layer");

        var database = document.Database;
        var created = new List<Dictionary<string, object?>>();
        using (var transaction = database.TransactionManager.StartTransaction())
        {
            var blockTable = (BlockTable)transaction.GetObject(
                database.BlockTableId,
                OpenMode.ForRead);
            if (!blockTable.Has(blockName))
            {
                throw new ToolException(
                    "block_not_found",
                    $"Block '{blockName}' does not exist.");
            }

            var blockDef = (BlockTableRecord)transaction.GetObject(
                blockTable[blockName],
                OpenMode.ForRead);
            var curveId = ToolContext.ResolveHandle(database, curveHandle);
            var curve = transaction.GetObject(curveId, OpenMode.ForRead, false) as Curve;
            if (curve == null)
            {
                throw new ToolException(
                    "unsupported_entity",
                    $"Handle '{curveHandle}' is not a curve.");
            }

            var totalLength = curve.GetDistanceAtParameter(curve.EndParam);
            var lastDistance = endDistance ?? totalLength;
            if (lastDistance > totalLength)
            {
                lastDistance = totalLength;
            }

            if (startDistance < 0 || startDistance > totalLength)
            {
                throw new ToolException(
                    "invalid_arguments",
                    "'start_distance' is outside the curve length.");
            }

            var space = (BlockTableRecord)transaction.GetObject(
                database.CurrentSpaceId,
                OpenMode.ForWrite);
            var definitionTags = new HashSet<string>(
                ReadAttributeDefinitions(blockDef, transaction)
                    .Select(item => item.Tag)
                    .Where(tag => !string.IsNullOrWhiteSpace(tag)),
                StringComparer.OrdinalIgnoreCase);

            var stationIndex = 0;
            var number = startNumber;
            for (var distance = startDistance;
                 distance <= lastDistance + 1e-9;
                 distance += spacing, stationIndex++)
            {
                var parameter = curve.GetParameterAtDistance(distance);
                var point = curve.GetPointAtParameter(parameter);
                var tangent = curve.GetFirstDerivative(parameter);
                var tangentX = tangent.X;
                var tangentY = tangent.Y;
                var tangentLength = Math.Sqrt(tangentX * tangentX + tangentY * tangentY);
                if (tangentLength < 1e-12)
                {
                    continue;
                }

                var normalX = -tangentY / tangentLength;
                var normalY = tangentX / tangentLength;
                var rotation = Math.Atan2(tangentY, tangentX);
                var sides = mode == "both"
                    ? new[] { 1, -1 }
                    : mode == "staggered"
                        ? new[] { stationIndex % 2 == 0 ? 1 : -1 }
                        : new[] { side };

                foreach (var currentSide in sides)
                {
                    var position = new Point3d(
                        point.X + normalX * offsetDistance * currentSide,
                        point.Y + normalY * offsetDistance * currentSide,
                        point.Z);
                    if (dryRun)
                    {
                        created.Add(new Dictionary<string, object?>
                        {
                            ["station"] = stationIndex,
                            ["distance"] = distance,
                            ["position"] = new[] { position.X, position.Y, position.Z }
                        });
                        continue;
                    }

                    var layer = !string.IsNullOrWhiteSpace(layerOverride)
                        ? layerOverride!
                        : (args.GetString("layer", "0") ?? "0");
                    context.EnsureLayer(database, transaction, layer);
                    var attributes = new Dictionary<string, string>(
                        template,
                        StringComparer.OrdinalIgnoreCase);
                    var replacement = prefix + number.ToString(CultureInfo.InvariantCulture) + suffix;
                    if (!string.IsNullOrWhiteSpace(numberTag) &&
                        definitionTags.Contains(numberTag!))
                    {
                        attributes[numberTag!] = replacement;
                    }

                    foreach (var tag in definitionTags)
                    {
                        if (attributes.TryGetValue(tag, out var value) &&
                            value != null &&
                            value.Contains("{n}"))
                        {
                            attributes[tag] = value.Replace("{n}", replacement);
                        }
                    }

                    var reference = CreateReference(
                        database,
                        transaction,
                        space,
                        blockDef,
                        position,
                        alignRotation ? rotation : 0,
                        scale,
                        layer,
                        attributes);
                    created.Add(new Dictionary<string, object?>
                    {
                        ["handle"] = reference.Handle.ToString(),
                        ["station"] = stationIndex,
                        ["distance"] = distance,
                        ["position"] = new[] { position.X, position.Y, position.Z },
                        ["layer"] = layer
                    });
                }

                number++;
            }

            if (!dryRun)
            {
                transaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "layout_blocks_along_curve",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["count"] = created.Count,
            ["created"] = created
        };
    }

    private static BlockReference CreateReference(
        Database database,
        Transaction transaction,
        BlockTableRecord space,
        BlockTableRecord blockDef,
        Point3d position,
        double rotationRadians,
        double scale,
        string layer,
        Dictionary<string, string>? attributeValues)
    {
        var reference = new BlockReference(position, blockDef.ObjectId)
        {
            Layer = layer,
            Rotation = rotationRadians,
            ScaleFactors = new Scale3d(scale, scale, scale)
        };
        space.AppendEntity(reference);
        transaction.AddNewlyCreatedDBObject(reference, true);
        var definitions = ReadAttributeDefinitions(blockDef, transaction);
        foreach (var definition in definitions)
        {
            var attribute = new AttributeReference();
            attribute.SetAttributeFromBlock(definition, reference.BlockTransform);
            if (attributeValues != null &&
                attributeValues.TryGetValue(definition.Tag ?? string.Empty, out var text) &&
                text != null)
            {
                attribute.TextString = text;
            }
            else if (!string.IsNullOrWhiteSpace(definition.TextString))
            {
                attribute.TextString = definition.TextString;
            }

            reference.AttributeCollection.AppendAttribute(attribute);
            transaction.AddNewlyCreatedDBObject(attribute, true);
        }

        return reference;
    }

    private static void AddAttributeDefinitions(
        Database database,
        Transaction transaction,
        BlockTableRecord record,
        List<JsonArgs> definitions)
    {
        foreach (var item in definitions)
        {
            var tag = item.RequireString("tag");
            var definition = new AttributeDefinition
            {
                Tag = tag,
                Prompt = item.GetString("prompt", tag) ?? tag,
                TextString = item.GetString("default_value", string.Empty) ?? string.Empty,
                Height = item.GetDouble("height", 3.5),
                Layer = "0",
                Position = DrawingTools.ToPoint3d(item.GetPoint("position") ?? new[] { 0.0, 0.0 }),
                Rotation = item.GetDouble("rotation_deg", 0) * Math.PI / 180.0
            };
            record.AppendEntity(definition);
            transaction.AddNewlyCreatedDBObject(definition, true);
        }
    }

    private static List<AttributeDefinition> ReadAttributeDefinitions(
        BlockTableRecord record,
        Transaction transaction)
    {
        var definitions = new List<AttributeDefinition>();
        foreach (ObjectId id in record)
        {
            if (transaction.GetObject(id, OpenMode.ForRead, false) is AttributeDefinition definition)
            {
                definitions.Add(definition);
            }
        }

        return definitions;
    }

    private static Dictionary<string, string> ReadAttributeValues(
        BlockReference reference,
        Transaction transaction)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ObjectId attributeId in reference.AttributeCollection)
        {
            if (attributeId.IsNull || attributeId.IsErased)
            {
                continue;
            }

            if (transaction.GetObject(attributeId, OpenMode.ForRead, false) is AttributeReference attribute)
            {
                values[attribute.Tag ?? string.Empty] = attribute.TextString ?? string.Empty;
            }
        }

        return values;
    }

    private static Dictionary<string, string>? ToStringDictionary(
        Dictionary<string, object?>? source)
    {
        if (source == null)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source)
        {
            result[pair.Key] = Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        return result;
    }

    private static int SyncBlockReferences(
        Transaction transaction,
        BlockTableRecord blockDef,
        List<AttributeDefinition> definitions,
        ToolContext context)
    {
        var definitionByTag = definitions
            .Where(item => !string.IsNullOrWhiteSpace(item.Tag))
            .ToDictionary(item => item.Tag, StringComparer.OrdinalIgnoreCase);
        var database = blockDef.Database;
        var synced = 0;
        var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
        foreach (ObjectId spaceId in blockTable)
        {
            var space = transaction.GetObject(spaceId, OpenMode.ForRead, false) as BlockTableRecord;
            if (space == null || space.IsFromExternalReference)
            {
                continue;
            }

            foreach (ObjectId entityId in space)
            {
                var reference = transaction.GetObject(entityId, OpenMode.ForRead, false) as BlockReference;
                if (reference == null ||
                    reference.BlockTableRecord != blockDef.ObjectId)
                {
                    continue;
                }

                context.EnsureEntityWritable(reference);
                reference.UpgradeOpen();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ObjectId attributeId in reference.AttributeCollection)
                {
                    if (attributeId.IsNull || attributeId.IsErased)
                    {
                        continue;
                    }

                    var attribute = transaction.GetObject(attributeId, OpenMode.ForWrite, false)
                        as AttributeReference;
                    if (attribute == null)
                    {
                        continue;
                    }

                    if (!definitionByTag.ContainsKey(attribute.Tag ?? string.Empty))
                    {
                        attribute.Erase();
                    }
                    else
                    {
                        seen.Add(attribute.Tag ?? string.Empty);
                    }
                }

                foreach (var definition in definitions)
                {
                    if (string.IsNullOrWhiteSpace(definition.Tag) ||
                        seen.Contains(definition.Tag))
                    {
                        continue;
                    }

                    var attribute = new AttributeReference();
                    attribute.SetAttributeFromBlock(definition, reference.BlockTransform);
                    attribute.TextString = definition.TextString ?? string.Empty;
                    reference.AttributeCollection.AppendAttribute(attribute);
                    transaction.AddNewlyCreatedDBObject(attribute, true);
                }

                synced++;
            }
        }

        return synced;
    }
}