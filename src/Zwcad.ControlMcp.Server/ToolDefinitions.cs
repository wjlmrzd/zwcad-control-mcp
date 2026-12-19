namespace Zwcad.ControlMcp.Server;

internal static class ToolDefinitions
{
    public static object[] All { get; } =
    {
        new
        {
            name = "get_zwcad_context",
            title = "Get ZWCAD contexts",
            description = "List all currently available ZWCAD instance and document contexts. If multiple contexts are returned, ask the user to identify the target document before subsequent tool calls in ZWCAD.",
            inputSchema = EmptyInput(),
            outputSchema = new
            {
                type = "object",
                required = new[] { "contexts" },
                properties = new
                {
                    contexts = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            required = new[] { "instance_id", "document_id", "document_path", "cad_version" },
                            properties = new
                            {
                                instance_id = new { type = "string" },
                                document_id = new { type = "string" },
                                document_path = new { type = new[] { "string", "null" } },
                                cad_version = new { type = "string" }
                            },
                            additionalProperties = false
                        }
                    }
                },
                additionalProperties = false
            },
            annotations = ReadOnlyAnnotations()
        },
        new
        {
            name = "select_entities",
            title = "Save ZWCAD selection",
            description = "Save a selection set from the specified ZWCAD document and return its selection_id, JSON file path, summary, and entity details when the selection is within the server detail threshold. Use selection_mode=user_choice to ask the user to select entities, or selection_mode=preselection to save entities already selected in ZWCAD. Pass the returned selection_id to run_csharp, run_lisp, or capture.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    selection_mode = new
                    {
                        type = "string",
                        @enum = new[] { "user_choice", "preselection" },
                        @default = "user_choice"
                    },
                    prompt = new { type = "string", description = "Prompt shown in ZWCAD for user_choice mode." },
                    label = new { type = "string", description = "Optional human-readable label." },
                    user_interaction_timeout_ms = InteractionTimeout()
                },
                additionalProperties = false
            },
            outputSchema = SelectionOutputSchema(),
            annotations = new
            {
                readOnlyHint = false,
                destructiveHint = false,
                idempotentHint = false,
                openWorldHint = false
            }
        },
        new
        {
            name = "run_csharp",
            title = "Run C# in ZWCAD",
            description = "Compile and execute trusted C# code in the specified active ZWCAD document. The code argument is a method body, not a complete program. It is wrapped as IZwcadScript.Execute(ZwcadScriptContext Cad) with common System, LINQ, System.Numerics, threading, ZWCAD, and plugin namespaces imported. Use Cad.Document, Cad.Database, Cad.Editor, Cad.Selection, Cad.CancellationToken, Cad.WriteLine(value), and Cad.ThrowIfCancellationRequested(). If selection_id is provided, the saved selection is resolved at execution time and exposed through Cad.Selection. The script runs synchronously in the active ZWCAD command context. It is trusted code; do not create background threads, timers, long-lived event handlers, or persistent static state. There is no implicit database transaction.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "code" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    selection_id = SelectionId(),
                    code = new { type = "string", minLength = 1, description = "C# method-body code inserted into IZwcadScript.Execute." },
                    timeout_ms = new { type = "integer", minimum = 1000, maximum = 900000, @default = 30000 }
                },
                additionalProperties = false
            },
            outputSchema = ExecutionOutputSchema(),
            annotations = new
            {
                readOnlyHint = false,
                destructiveHint = true,
                idempotentHint = false,
                openWorldHint = true
            }
        },
        new
        {
            name = "run_lisp",
            title = "Run LISP in ZWCAD",
            description = "Evaluate one or more ZWCAD LISP expressions in the specified active ZWCAD document. The code is wrapped in (progn ...), and a supplied selection_id is exposed as *zwmcp-selection*. Interactive functions such as ssget, entsel, and getpoint may wait for user input in ZWCAD. The code runs in the active ZWCAD command context and may modify the drawing or execute CAD commands.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "code" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    selection_id = SelectionId(),
                    code = new { type = "string", minLength = 1, description = "One or more ZWCAD LISP expressions." },
                    timeout_ms = new { type = "integer", minimum = 1000, maximum = 900000, @default = 30000 }
                },
                additionalProperties = false
            },
            outputSchema = ExecutionOutputSchema(),
            annotations = new
            {
                readOnlyHint = false,
                destructiveHint = true,
                idempotentHint = false,
                openWorldHint = true
            }
        },
        new
        {
            name = "capture",
            title = "Capture ZWCAD PNG",
            description = "Capture a PNG image from the specified active ZWCAD document. Use source=selection_id to capture an existing saved selection, or source=window to ask the user to specify a rectangular window in ZWCAD. The PNG is returned directly as MCP image content and is not saved as a persistent file by default. This tool does not return PDF or entity details and does not modify CAD data.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "source" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    source = new
                    {
                        type = "string",
                        @enum = new[] { "selection_id", "window" }
                    },
                    selection_id = SelectionId(),
                    prompt = new { type = "string", description = "Prompt shown in ZWCAD when source=window." },
                    dpi = new { type = "integer", minimum = 72, maximum = 300, @default = 150, description = "PNG rendering resolution (clamped to 72-300)." },
                    user_interaction_timeout_ms = InteractionTimeout()
                },
                additionalProperties = false
            },
            outputSchema = CaptureOutputSchema(),
            annotations = new
            {
                readOnlyHint = true,
                destructiveHint = false,
                idempotentHint = true,
                openWorldHint = false
            }
        },
        new
        {
            name = "scan_sheets",
            title = "Scan drawing sheets",
            description = "Read-only. Scan model and paper spaces for title blocks and sheet frames (closed rectangular polylines) and return a sheet index with sheet name, sheet number, scale, attributes, frame layer and bbox. Use frame_layers to restrict candidate frame layers and title_block_patterns to restrict title block names (wildcards allowed).",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    frame_layers = new { type = "array", items = new { type = "string" } },
                    title_block_patterns = new { type = "array", items = new { type = "string" } },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = ReadOnlyAnnotations()
        },
        new
        {
            name = "query_region",
            title = "Query entities in region",
            description = "Read-only. Query entities in the current space filtered by bbox (4 numbers [minX,minY,maxX,maxY]), layers (wildcards allowed) and entity_types (LINE, LWPOLYLINE, CIRCLE, ARC, INSERT, DIMENSION, TEXT, MTEXT, HATCH, PROXY, TABLE...). mode=summary returns counts by layer/type; mode=detail returns serialized entities with paging (offset/limit up to 2000). Proxy entities are described by their original class/application without running app code.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    bbox = new { type = "array", items = new { type = "number" }, minItems = 4, maxItems = 4 },
                    layers = new { type = "array", items = new { type = "string" } },
                    entity_types = new { type = "array", items = new { type = "string" } },
                    skip_frozen_or_off = new { type = "boolean", @default = true },
                    mode = new { type = "string", @enum = new[] { "summary", "detail" }, @default = "summary" },
                    offset = new { type = "integer", minimum = 0, @default = 0 },
                    limit = new { type = "integer", minimum = 1, maximum = 2000, @default = 200 },
                    include_proxy_geometry = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = ReadOnlyAnnotations()
        },
        new
        {
            name = "draw_geometry_batch",
            title = "Draw geometry batch",
            description = "Write tool. Draw multiple lines, polylines (bulges/widths/closed), circles, arcs and hatches in a single transaction and one undo group. Layers are auto-created. Set dry_run=true to validate without creating. Blocked by read_only and protected_layers.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "entities" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    entities = new { type = "array", items = new { type = "object" } },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "edit_geometry_ops",
            title = "Edit geometry operations",
            description = "Write tool. Apply ordered operations (move, rotate, scale, delete, offset, break, fillet) to entities by handle in a single transaction and one undo group. Respects protected_layers and dry_run.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "operations" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    operations = new { type = "array", items = new { type = "object" } },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "create_dimensions_batch",
            title = "Create dimensions batch",
            description = "Write tool. Create linear, aligned, radius, diameter, continue (chain) dimensions and MLeaders in one transaction. Supports inheriting dimstyle data from reference_dim_handle or dim_style and per-dimension text_override/dry_run.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "dimensions" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    dimensions = new { type = "array", items = new { type = "object" } },
                    dim_style = new { type = "string" },
                    reference_dim_handle = new { type = "string" },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "create_rich_mtext",
            title = "Create rich MText",
            description = "Write tool. Create MText with per-segment font control codes (segments: text, font_type ttf|shx, font_name, height_scale, bold/italic/charset/pitch). Generates \\fTTF|...; for TTF and \\FSHX; for SHX, validates fonts exist, and reports missing_fonts without failing.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "position" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    position = new { type = "array", items = new { type = "number" } },
                    layer = new { type = "string", @default = "0" },
                    text_height = new { type = "number", @default = 3.5 },
                    width = new { type = "number", @default = 100 },
                    rotation_deg = new { type = "number", @default = 0 },
                    attachment = new { type = "string", @default = "TopLeft" },
                    text_style = new { type = "string" },
                    segments = new { type = "array", items = new { type = "object" } },
                    contents = new { type = "string" },
                    raw_contents = new { type = "string" },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "create_table",
            title = "Create table",
            description = "Write tool. Create a ZWCAD Table entity from a 2D string array (rows) at position, with column widths, row height and optional cell text height.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "position", "rows" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    position = new { type = "array", items = new { type = "number" } },
                    rows = new { type = "array", items = new { type = "array", items = new { type = "string" } } },
                    layer = new { type = "string", @default = "0" },
                    row_height = new { type = "number", @default = 6 },
                    column_widths = new { type = "array", items = new { type = "number" } },
                    column_width = new { type = "number", @default = 25 },
                    text_height = new { type = "number" },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "clone_and_update_blocks",
            title = "Clone block references",
            description = "Write tool. Clone a source block reference (source_handle) to one or more target positions with per-target rotation/scale/layer/attribute updates. AttributeReferences are rebuilt from the block definition so attributes are never lost.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "source_handle" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    source_handle = new { type = "string" },
                    targets = new { type = "array", items = new { type = "object" } },
                    positions = new { type = "array", items = new { type = "array", items = new { type = "number" } } },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "define_or_sync_block",
            title = "Define or sync block",
            description = "Write tool. action=create defines a block from attribute_definitions/entities or collected handles (collect_handles); action=sync updates every block reference's attributes to match the block definition (ATTSYNC equivalent); create_and_sync both. Base point is locked to base_point.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "block_name" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    action = new { type = "string", @enum = new[] { "create", "sync", "create_and_sync" }, @default = "create" },
                    block_name = new { type = "string" },
                    base_point = new { type = "array", items = new { type = "number" } },
                    attribute_definitions = new { type = "array", items = new { type = "object" } },
                    entities = new { type = "array", items = new { type = "object" } },
                    collect_handles = new { type = "array", items = new { type = "string" } },
                    erase_sources = new { type = "boolean", @default = true },
                    insert = new { type = "array", items = new { type = "object" } },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "layout_blocks_along_curve",
            title = "Layout blocks along curve",
            description = "Write tool. Insert block references at fixed spacing along a curve entity (curve_handle), rotated to the tangent if align_rotation=true, offset to normal side. mode=single|both|staggered. Auto-numbering via number_tag/prefix/suffix or {n} placeholders in attributes.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "curve_handle", "block_name", "spacing" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    curve_handle = new { type = "string" },
                    block_name = new { type = "string" },
                    spacing = new { type = "number" },
                    offset = new { type = "number", @default = 0 },
                    mode = new { type = "string", @enum = new[] { "single", "both", "staggered" }, @default = "single" },
                    side = new { type = "integer", @default = 1 },
                    start_distance = new { type = "number", @default = 0 },
                    end_distance = new { type = "number" },
                    start_number = new { type = "integer", @default = 1 },
                    number_tag = new { type = "string" },
                    prefix = new { type = "string", @default = "" },
                    suffix = new { type = "string", @default = "" },
                    attributes = new { type = "object" },
                    layer = new { type = "string" },
                    align_rotation = new { type = "boolean", @default = true },
                    scale = new { type = "number", @default = 1 },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        },
        new
        {
            name = "import_from_template",
            title = "Import from template DWG",
            description = "Write tool. Silently open a template DWG and import selected blocks, text styles, dim styles, linetypes and layers into the current drawing. Specify 'import' items ({type,name}) or shorthand lists. Existing records and xrefs are skipped.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "instance_id", "document_id", "template_path" },
                properties = new
                {
                    instance_id = InstanceId(),
                    document_id = DocumentId(),
                    template_path = new { type = "string" },
                    import = new { type = "array", items = new { type = "object" } },
                    blocks = new { type = "array", items = new { type = "string" } },
                    text_styles = new { type = "array", items = new { type = "string" } },
                    dim_styles = new { type = "array", items = new { type = "string" } },
                    linetypes = new { type = "array", items = new { type = "string" } },
                    layers = new { type = "array", items = new { type = "string" } },
                    dry_run = new { type = "boolean", @default = false },
                    timeout_ms = TimeoutProperty()
                },
                additionalProperties = false
            },
            outputSchema = GenericOutputSchema(),
            annotations = WriteAnnotations()
        }
    };

    private static object TimeoutProperty() => new
    {
        type = "integer",
        minimum = 1000,
        maximum = 900000,
        @default = 60000
    };

    private static object GenericOutputSchema() => new
    {
        type = "object",
        required = new[] { "status" },
        properties = new
        {
            status = new { type = "string" },
            message = new { type = new[] { "string", "null" } },
            result = new { type = new[] { "object", "null" } }
        },
        additionalProperties = true
    };

    private static object WriteAnnotations() => new
    {
        readOnlyHint = false,
        destructiveHint = true,
        idempotentHint = false,
        openWorldHint = false
    };

    private static object EmptyInput() => new
    {
        type = "object",
        additionalProperties = false
    };

    private static object InstanceId() => new
    {
        type = "string",
        description = "ZWCAD instance_id returned by get_zwcad_context."
    };

    private static object DocumentId() => new
    {
        type = "string",
        description = "ZWCAD document_id returned by get_zwcad_context. The document must remain active for interactive operations."
    };

    private static object SelectionId() => new
    {
        type = "string",
        description = "Opaque selection_id returned by select_entities. Pass it unchanged; do not invent or modify it."
    };

    private static object InteractionTimeout() => new
    {
        type = "integer",
        minimum = 1000,
        maximum = 900000,
        @default = 600000
    };

    private static object ReadOnlyAnnotations() => new
    {
        readOnlyHint = true,
        destructiveHint = false,
        idempotentHint = true,
        openWorldHint = false
    };

    private static object SelectionOutputSchema() => new
    {
        type = "object",
        required = new[] { "selection_id", "selection_path", "entity_count", "summary", "truncated" },
        properties = new
        {
            selection_id = new { type = "string" },
            selection_path = new { type = "string" },
            entity_count = new { type = "integer" },
            truncated = new { type = "boolean" },
            summary = new { type = "object" },
            entities = new { type = "array", items = new { type = "object" }, description = "Included only when the entity count is at most 500." }
        },
        additionalProperties = false
    };

    private static object ExecutionOutputSchema() => new
    {
        type = "object",
        required = new[] { "status", "output" },
        properties = new
        {
            status = new { type = "string" },
            result = new { type = new[] { "object", "null" } },
            output = new { type = "array", items = new { type = "string" } },
            diagnostics = new { type = "array", items = new { type = "object" } },
            message = new { type = new[] { "string", "null" } }
        },
        additionalProperties = false
    };

    private static object CaptureOutputSchema() => new
    {
        type = "object",
        required = new[] { "status", "width", "height", "dpi" },
        properties = new
        {
            status = new { type = "string" },
            width = new { type = "integer" },
            height = new { type = "integer" },
            dpi = new { type = "integer" },
            message = new { type = new[] { "string", "null" } }
        },
        additionalProperties = false
    };
}
