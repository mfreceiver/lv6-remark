#:project ../src/Lv6.Remark/Lv6.Remark.csproj
#:package Avalonia.Headless
#:package Avalonia.Skia
#:package SkiaSharp.NativeAssets.Linux
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property PublishTrimmed=true
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property TrimMode=partial
#:property Lv6FrameworkDependentTrim=true
#:property RollForward=LatestPatch
#:property TreatWarningsAsErrors=true

using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Lv6.Remark.Hosting;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = Encoding.UTF8;
int? operationIndex = null;
bool validating = true;
string? committed = null;
try
{
    if (CliGuide.Print(args)) return 0;
    Require(args.Length >= 2, "Expected command and input. See --help.");
    string command = args[0], input = Path.GetFullPath(args[1]);
    Require(ImageImportDispatcher.IsSupportedExtension(input) &&
        !input.EndsWith(".mtif", StringComparison.OrdinalIgnoreCase), "Unsupported input.");
    bool restore = command == "restore";
    bool flat = command is "preview" or "export";
    bool edit = command is "add" or "update" or "move" or "delete" or "reorder";
    Require(CliGuide.Commands.ContainsKey(command), "Unknown command. See --help.");
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    int start = command == "add" ? 3 : 2;
    Require(args.Length >= start, "Missing annotation type.");
    for (int i = start; i < args.Length; i++)
    {
        string key = args[i];
        Require(key == "-o" || key.StartsWith("--", StringComparison.Ordinal), "Invalid option: " + key);
        string value;
        if (CliGuide.IsSwitch(key)) value = "true";
        else
        {
            Require(++i < args.Length, "Missing value: " + key);
            value = args[i];
        }
        Require(options.TryAdd(key, value), "Duplicate option: " + key);
    }
    options.Remove("--json");
    bool dry = options.Remove("--dry-run");
    string? output = options.Remove("-o", out var target) ? Path.GetFullPath(target) : null;
    bool previous = command == "list" && options.Remove("--previous");
    bool inPlace = options.Remove("--in-place");
    if (inPlace)
    {
        Require((restore || edit || command == "apply") && output == null && input.EndsWith(".ftif", StringComparison.OrdinalIgnoreCase),
            "--in-place requires an FTIF edit without -o.");
        Require(File.Exists(input) && (File.GetAttributes(input) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) == 0,
            "Expected a writable, non-link FTIF file.");
        output = input;
    }
    string? export = flat ? output : options.Remove("--export", out var extra) ? Path.GetFullPath(extra) : null;
    Require(command == "list" ? output == null && export == null && !dry : output != null || dry, "Invalid or missing -o.");
    Require(!flat || !options.ContainsKey("--export"), "Unexpected --export.");
    Require(output == null || export == null || flat || !string.Equals(output, export, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "Output paths must differ.");
    if (!flat && output != null) Require(output.EndsWith(".ftif", StringComparison.OrdinalIgnoreCase), "Expected .ftif.");
    ExportFormat format = export == null ? ExportFormat.Png : Path.GetExtension(export).ToLowerInvariant() switch
    {
        ".png" => ExportFormat.Png, ".jpg" or ".jpeg" => ExportFormat.Jpeg,
        ".tif" or ".tiff" => ExportFormat.Tiff, _ => throw new ArgumentException("Unsupported output format.")
    };
    foreach (var path in new[] { inPlace ? null : output, export }.OfType<string>())
        Require(Directory.Exists(Path.GetDirectoryName(path)) && !File.Exists(path) && !Directory.Exists(path),
            "Expected a new file in an existing directory: " + path);
    bool hasQuality = options.Remove("--quality", out var q);
    Require(!hasQuality || (export != null && format == ExportFormat.Jpeg), "--quality requires JPEG output.");
    int quality = hasQuality ? int.Parse(q!) : CliGuide.Quality;
    int edge = export != null && options.Remove("--max-size", out var size) ? int.Parse(size) :
        command == "preview" ? CliGuide.PreviewEdge : int.MaxValue;
    Require(quality is >= 1 and <= 100 && edge > 0, "Invalid quality or size.");
    var operations = new JsonArray();
    if (command == "apply")
    {
        Require(options.Remove("--script", out var script), "Missing --script.");
        using var reader = script == "-" ? Console.OpenStandardInput() : File.OpenRead(script!);
        JsonNode? root = JsonNode.Parse(reader, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        Require(root is JsonObject, "Expected script object.");
        var batch = (JsonObject)root!;
        Require(batch.Count == 2 && batch["version"] is JsonValue version && version.TryGetValue<int>(out int v) && v == 1,
            "Expected script version 1.");
        Require(batch["operations"] is JsonArray, "Expected operations array.");
        operations = (JsonArray)batch["operations"]!;
    }
    Require(!inPlace || restore || edit || operations.Count > 0, "Empty in-place batch.");
    if (edit)
    {
        var op = new JsonObject { ["op"] = command };
        if (command == "add") op.Add("type", args[2]);
        foreach (var (flag, value) in options)
        {
            string key = CliGuide.FieldName(flag);
            if (key is "front" or "back") op.Add("position", key);
            else if (CliGuide.Kind(key) == "point") op.Add(key, JsonNode.Parse("[" + value + "]"));
            else if (key == "points") op.Add(key, JsonNode.Parse(value));
            else if (CliGuide.Kind(key) == "string") op.Add(key, value);
            else op.Add(key, JsonNode.Parse(value));
        }
        operations.Add((JsonNode)op);
        options.Clear();
    }
    Require(options.Count == 0, "Unexpected option: " + options.Keys.FirstOrDefault());
    var limits = new FtifLimits();
    var serializer = new TraceSerializer();
    validating = false;
    AppBuilder.Configure<AvaloniaApp>().UseSkia().WithInterFont()
        .With(new FontManagerOptions
        {
            DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
            FontFallbacks = [new FontFallback { FontFamily = new FontFamily("fonts:lv6#Droid Sans Fallback") }]
        })
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .SetupWithoutStarting();
    var fonts = new CliFonts();
    using (var stream = File.OpenRead(CliFonts.PathToFont()))
        Require(fonts.TryAddGlyphTypeface(stream, out _), "Cannot load CLI font.");
    FontManager.Current.AddFontCollection(fonts);
    Application.Current!.Resources["BatchAnnotationFont"] = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
    SynchronizationContext.SetSynchronizationContext(null);
    var (doc, savedComposite) = BatchDocument.OpenAsync(input, default).GetAwaiter().GetResult();
    validating = true;
    Require(flat || (!doc.FlatReadOnly && (!input.EndsWith(".ftif", StringComparison.OrdinalIgnoreCase) || doc.IsFtifProject)),
        "Input is not editable.");
    var source = doc.BaseOrFlat;
    var items = (previous || restore ? BatchDocument.Previous(doc).Annotations : doc.Objects).ToList();
    var refs = new Dictionary<string, Guid>(StringComparer.Ordinal);
    var numbers = items.OfType<NumberAnnotation>().Select(n => n.Number).ToHashSet();
    var now = DateTimeOffset.UtcNow;
    var canvas = new TraceCanvas(source.Width, source.Height);
    var header = doc.Header ?? new TraceHeader(TraceSerializer.CurrentVersion, "lv6-remark", now, now,
        new TraceSource(Path.GetFileName(input), source.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32"), canvas);
    for (int i = 0; i < operations.Count; i++)
    {
        operationIndex = i;
        var operation = operations[i]?.AsObject() ?? throw new ArgumentException("Empty operation.");
        bool geometryChanged = operation["op"]?.GetValue<string>() is "add" or "move" ||
            new[] { "x", "y", "width", "height", "from", "to", "points" }.Any(operation.ContainsKey);
        var changed = Apply(operation, items, refs, numbers);
        Require(items.Count <= limits.MaxAnnotations, "Too many annotations.");
        if (changed != null)
        {
            if (geometryChanged) ValidateGeometry(changed, source.Width, source.Height);
            _ = serializer.Serialize(new AnnotationTrace(header, [changed]), limits);
        }
    }
    // A whole-document limit cannot be attributed to one operation.
    operationIndex = null;
    var snapshot = new AnnotationTrace(header with { ModifiedAt = now }, items);
    var trace = flat || command == "list" ? serializer.Serialize(snapshot, limits) : BatchDocument.Serialize(snapshot, source);
    validating = false;
    if (command != "list")
    {
        PixelBuffer composite = !restore && operations.Count == 0 && savedComposite != null
            ? savedComposite : BatchDocument.Render(source, serializer.Deserialize(trace, canvas, limits).Annotations);
        if (!dry && !flat)
        {
            Task.Run(() => BatchDocument.WriteProjectAsync(output!, doc, composite, trace, inPlace, default)).GetAwaiter().GetResult();
            committed = output;
        }
        if (!dry && export != null)
        {
            if (edge < Math.Max(composite.Width, composite.Height)) composite = PixelBridge.Resize(composite, edge);
            Task.Run(() => BatchDocument.ExportAsync(export, composite, doc.Dpi, format, quality, default)).GetAwaiter().GetResult();
        }
    }
    var refsNode = new JsonObject();
    foreach (var (key, value) in refs) refsNode[key] = value.ToString();
    var warnings = new JsonArray();
    foreach (var warning in doc.Warnings) warnings.Add((JsonNode?)warning.ToString());
    if (doc.Notice is { } notice) warnings.Add((JsonNode?)notice);
    var result = new JsonObject
    {
        ["success"] = true, ["dryRun"] = dry, ["document"] = committed, ["export"] = dry ? null : export,
        ["canvas"] = new JsonObject { ["width"] = source.Width, ["height"] = source.Height },
        ["annotationCount"] = items.Count, ["refs"] = refsNode,
        ["annotations"] = JsonNode.Parse(trace)!["annotations"]!.DeepClone(), ["readOnly"] = doc.FlatReadOnly,
        ["warnings"] = warnings
    };
    Console.WriteLine(result.ToJsonString(CliGuide.Json));
    return 0;
}
catch (Exception ex)
{
    int code = validating && ex is not (IOException or UnauthorizedAccessException) ? 2 : 1;
    Console.Error.WriteLine(new JsonObject
    {
        ["success"] = false, ["code"] = code, ["operationIndex"] = operationIndex,
        ["document"] = committed, ["error"] = ex.GetBaseException().Message
    }.ToJsonString(CliGuide.Json));
    return code;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new ArgumentException(message);
}

static Annotation? Apply(JsonObject op, List<Annotation> items, Dictionary<string, Guid> refs, HashSet<int> numbers)
{
    string action = TakeString(op, "op", true)!;
    if (action == "add")
    {
        string type = TakeString(op, "type", true)!;
        string? reference = TakeString(op, "ref", false);
        Require(reference == null || (reference.Length > 0 && !refs.ContainsKey(reference)), "Invalid or duplicate ref.");
        var item = NewAnnotation(type);
        SetProperties(op, item, true);
        Require(op.Count == 0, "Unexpected field: " + op.FirstOrDefault().Key);
        if (item is NumberAnnotation addedNumber) Require(numbers.Add(addedNumber.Number), "Duplicate number.");
        items.Add(item);
        if (reference != null) refs.Add(reference, item.Id);
        return item;
    }
    string? id = TakeString(op, "id", false);
    string? targetRef = TakeString(op, "ref", false);
    Require((id == null) != (targetRef == null), "Specify exactly one of id or ref.");
    Guid key = default;
    if (id != null) Require(Guid.TryParse(id, out key) && key != Guid.Empty, "Invalid id.");
    else Require(refs.TryGetValue(targetRef!, out key), "Unknown ref.");
    int index = items.FindIndex(a => a.Id == key);
    Require(index >= 0, "Annotation not found.");
    Annotation current = items[index];
    if (current.IsLocked)
        Require(action == "update" && op.Count == 1 && op["locked"]?.GetValue<bool>() == false,
            "Locked annotation must be explicitly unlocked first.");
    switch (action)
    {
        case "delete":
            if (current is NumberAnnotation deletedNumber) numbers.Remove(deletedNumber.Number);
            items.RemoveAt(index);
            break;
        case "reorder":
            string position = TakeString(op, "position", true)!;
            int destination = position switch
            {
                "front" => items.Count - 1,
                "back" => 0,
                _ => int.TryParse(position, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : -1
            };
            Require(destination >= 0 && destination < items.Count, "Invalid position.");
            items.RemoveAt(index);
            items.Insert(destination, current);
            break;
        case "move":
            float dx = TakeFloat(op, "dx", true), dy = TakeFloat(op, "dy", true);
            BatchDocument.Move(current, dx, dy);
            break;
        case "update":
            int? oldNumber = current is NumberAnnotation numbered ? numbered.Number : null;
            string? newType = TakeString(op, "type", false);
            if (newType != null)
            {
                Require((current is BlurAnnotation or PixelateAnnotation or AverageAnnotation) &&
                    (newType is "blur" or "pixelate" or "average"), "Only blur, pixelate and average can be switched.");
                bool sameType = newType switch
                {
                    "blur" => current is BlurAnnotation,
                    "pixelate" => current is PixelateAnnotation,
                    "average" => current is AverageAnnotation,
                    _ => false
                };
                if (!sameType)
                {
                    var previousEffect = (BaseEffectAnnotation)current;
                    Require(newType != "average" || (!previousEffect.IsEllipse && !previousEffect.IsFreehand),
                        "Average requires a rectangular effect.");
                    Annotation replacement = NewAnnotation(newType);
                    replacement.Id = current.Id;
                    replacement.StartPoint = current.StartPoint;
                    replacement.EndPoint = current.EndPoint;
                    replacement.RotationAngle = current.RotationAngle;
                    replacement.StrokeColor = current.StrokeColor;
                    replacement.StrokeWidth = current.StrokeWidth;
                    replacement.FillColor = current.FillColor;
                    replacement.ShadowEnabled = current.ShadowEnabled;
                    replacement.ShadowColor = current.ShadowColor;
                    replacement.ShadowBlurRadius = current.ShadowBlurRadius;
                    replacement.ShadowOpacity = current.ShadowOpacity;
                    replacement.ShadowOffsetX = current.ShadowOffsetX;
                    replacement.ShadowOffsetY = current.ShadowOffsetY;
                    replacement.IsVisible = current.IsVisible;
                    replacement.IsLocked = current.IsLocked;
                    ((BaseEffectAnnotation)replacement).IsEllipse = previousEffect.IsEllipse;
                    ((BaseEffectAnnotation)replacement).IsFreehand = previousEffect.IsFreehand;
                    current = items[index] = replacement;
                }
            }
            SetProperties(op, current, false);
            if (oldNumber is int previous && current is NumberAnnotation updated && previous != updated.Number)
            {
                numbers.Remove(previous);
                Require(numbers.Add(updated.Number), "Duplicate number.");
            }
            break;
        default: throw new ArgumentException("Unknown operation: " + action);
    }
    Require(op.Count == 0, "Unexpected field: " + op.FirstOrDefault().Key);
    return action == "delete" ? null : current;
}

static void ValidateGeometry(Annotation item, int width, int height)
{
    var bounds = item.GetBounds();
    Require(float.IsFinite(bounds.Left) && float.IsFinite(bounds.Top) && float.IsFinite(bounds.Right) && float.IsFinite(bounds.Bottom), "Invalid geometry.");
    if (item is BaseEffectAnnotation)
        Require(bounds.Width >= 1 && bounds.Height >= 1 && bounds.Left < width && bounds.Top < height && bounds.Right > 0 && bounds.Bottom > 0,
            "Effect must have an area of at least one pixel intersecting the source.");
    if (item is LineAnnotation or ArrowAnnotation)
        Require(item.StartPoint != item.EndPoint, "Line endpoints must differ.");
}

static Annotation NewAnnotation(string type) => CliGuide.Shapes.TryGetValue(type, out var shape)
    ? shape.Create() : throw new ArgumentException("Unknown annotation type: " + type);

static void SetProperties(JsonObject op, Annotation a, bool adding)
{
    CliGuide.CheckFields(a, op);
    bool hasRect = op.ContainsKey("x") || op.ContainsKey("y") || op.ContainsKey("width") || op.ContainsKey("height");
    bool hasEnds = op.ContainsKey("from") || op.ContainsKey("to");
    Require(!(hasRect && hasEnds), "Use x/y/width/height or from/to, not both.");
    if (a is NumberAnnotation && (hasRect || hasEnds))
    {
        Require(!hasEnds && !op.ContainsKey("width") && !op.ContainsKey("height"), "Use x/y for the number center and fontSize for size.");
        float x = adding || op.ContainsKey("x") ? TakeFloat(op, "x", true) : a.StartPoint.X;
        float y = adding || op.ContainsKey("y") ? TakeFloat(op, "y", true) : a.StartPoint.Y;
        if (adding) a.StartPoint = a.EndPoint = new SKPoint(x, y);
        else BatchDocument.Move(a, x - a.StartPoint.X, y - a.StartPoint.Y);
    }
    else if (hasRect)
    {
        Require(a is not (ArrowAnnotation or LineAnnotation), "Use from/to for endpoints, or move for translation.");
        Require(a is not FreehandAnnotation, "Use points for freehand geometry.");
        var bounds = a.GetBounds();
        bool hasX = op.ContainsKey("x"), hasY = op.ContainsKey("y");
        float x = hasX ? TakeFloat(op, "x", true) : bounds.Left;
        float y = hasY ? TakeFloat(op, "y", true) : bounds.Top;
        bool hasWidth = op.ContainsKey("width"), hasHeight = op.ContainsKey("height");
        float w = hasWidth ? TakeFloat(op, "width", true) : bounds.Width;
        float h = hasHeight ? TakeFloat(op, "height", true) : bounds.Height;
        if (adding)
        {
            Require(hasX && hasY, "Missing x or y.");
            if (!hasWidth && a is TextAnnotation) w = CliGuide.TextWidth;
            if (!hasHeight && a is TextAnnotation) h = CliGuide.TextHeight;
            Require((hasWidth && hasHeight) || a is TextAnnotation, "Missing dimensions.");
        }
        Require(w > 0 && h > 0 && float.IsFinite(x + w) && float.IsFinite(y + h), "Invalid dimensions.");
        if (!adding) BatchDocument.Move(a, x - bounds.Left, y - bounds.Top);
        if (hasWidth || hasHeight || adding) { a.StartPoint = new SKPoint(x, y); a.EndPoint = new SKPoint(x + w, y + h); }
    }
    else if (hasEnds)
    {
        Require(a is not FreehandAnnotation, "Use points for freehand geometry.");
        a.StartPoint = TakePoint(op, "from"); a.EndPoint = TakePoint(op, "to");
    }
    else Require(!adding || a is FreehandAnnotation, "Missing geometry.");
    if (op.Remove("points", out var pts))
    {
        Require(a is FreehandAnnotation && pts is JsonArray && !hasRect && !hasEnds, "points requires freehand and cannot be combined with other geometry.");
        var points = pts!.AsArray().Select(Point).ToList();
        Require(points.Count >= 2, "Freehand requires at least two points.");
        ((FreehandAnnotation)a).Points = points;
        a.StartPoint = points[0]; a.EndPoint = points[^1];
    }
    else if (adding && a is FreehandAnnotation) throw new ArgumentException("Missing points.");
    if (op.Remove("color", out var color))
    {
        string value = ColorValue(color);
        if (a is TextAnnotation textColor) textColor.TextColor = value;
        else if (a is SpeechBalloonAnnotation balloonColor) balloonColor.TextColor = value;
        else if (a is NumberAnnotation numberColor) numberColor.TextColor = value;
        else { Require(a is not (BlurAnnotation or PixelateAnnotation or AverageAnnotation or HighlightAnnotation), "color is not supported for this effect."); a.StrokeColor = value; }
    }
    if (op.Remove("fill", out var fill)) { Require(a is not (BlurAnnotation or PixelateAnnotation or AverageAnnotation or MagnifyAnnotation), "fill is not supported for this effect."); a.FillColor = ColorValue(fill); }
    if (op.Remove("strokeWidth", out var sw)) { Require(a is not (BlurAnnotation or PixelateAnnotation or AverageAnnotation or HighlightAnnotation or TextAnnotation or NumberAnnotation), "strokeWidth is not supported for this type."); a.StrokeWidth = Float(sw); Require(a.StrokeWidth >= 0, "Invalid strokeWidth."); }
    if (op.Remove("rotation", out var rotation)) a.RotationAngle = Float(rotation);
    if (op.Remove("visible", out var visible)) a.IsVisible = visible!.GetValue<bool>();
    if (op.Remove("locked", out var locked)) a.IsLocked = locked!.GetValue<bool>();
    if (op.Remove("ellipse", out var ellipse)) { Require(a is BaseEffectAnnotation and not AverageAnnotation, "ellipse requires a supported effect."); ((BaseEffectAnnotation)a).IsEllipse = ellipse!.GetValue<bool>(); }
    if (op.Remove("amount", out var amount))
    {
        Require(a is BaseEffectAnnotation and not AverageAnnotation and not HighlightAnnotation, "amount is not supported for this type.");
        ((BaseEffectAnnotation)a).Amount = Float(amount);
        Require(((BaseEffectAnnotation)a).Amount > 0, "Invalid amount.");
    }
    if (op.Remove("text", out var text))
    {
        string value = text!.GetValue<string>();
        if (a is TextAnnotation t) t.Text = value;
        else if (a is SpeechBalloonAnnotation b) b.Text = value;
        else throw new ArgumentException("text requires text or speechBalloon.");
    }
    if (op.Remove("fontSize", out var fs))
    {
        float value = Float(fs); Require(value > 0, "Invalid fontSize.");
        if (a is TextAnnotation t) t.FontSize = value;
        else if (a is SpeechBalloonAnnotation b) b.FontSize = value;
        else if (a is NumberAnnotation n) n.FontSize = value;
        else throw new ArgumentException("fontSize requires text, speechBalloon or number.");
    }
    if (op.Remove("number", out var number)) { Require(a is NumberAnnotation, "number requires number type."); ((NumberAnnotation)a).Number = number!.GetValue<int>(); }
    if (op.Remove("source", out var source)) { Require(a is MagnifyAnnotation, "source requires magnify."); ((MagnifyAnnotation)a).SourcePoint = Point(source); }
    if (op.Remove("tail", out var tail))
    {
        if (a is NumberAnnotation n) n.SetTailPoint(Point(tail));
        else if (a is SpeechBalloonAnnotation b) b.SetTailPoint(Point(tail));
        else throw new ArgumentException("tail requires number or speechBalloon.");
    }
}

static string? TakeString(JsonObject obj, string name, bool required)
{
    if (!obj.Remove(name, out var value)) { Require(!required, "Missing " + name + "."); return null; }
    return value?.GetValue<string>() ?? throw new ArgumentException("Invalid " + name + ".");
}
static float TakeFloat(JsonObject obj, string name, bool required)
{
    if (!obj.Remove(name, out var value)) { Require(!required, "Missing " + name + "."); return 0; }
    return Float(value);
}
static float Float(JsonNode? value)
{
    float result = value?.GetValue<float>() ?? throw new ArgumentException("Missing number.");
    Require(float.IsFinite(result), "Number must be finite."); return result;
}
static SKPoint TakePoint(JsonObject obj, string name)
{
    Require(obj.Remove(name, out var value), "Missing " + name + "."); return Point(value);
}
static SKPoint Point(JsonNode? value)
{
    var array = value?.AsArray() ?? throw new ArgumentException("Expected point.");
    Require(array.Count == 2, "Point must contain two numbers."); return new SKPoint(Float(array[0]), Float(array[1]));
}
static string ColorValue(JsonNode? node)
{
    string value = node?.GetValue<string>() ?? throw new ArgumentException("Invalid color.");
    Require(value.Equals("transparent", StringComparison.OrdinalIgnoreCase) || SKColor.TryParse(value, out _), "Invalid color.");
    return value;
}

sealed class CliFonts : FontCollectionBase
{
    public override Uri Key { get; } = new("fonts:lv6");

    public static string PathToFont([System.Runtime.CompilerServices.CallerFilePath] string script = "")
    {
        const string relative = "fonts/DroidSansFallbackFull.ttf";
        string deployed = Path.Combine(AppContext.BaseDirectory, relative);
        return File.Exists(deployed) ? deployed : Path.Combine(Path.GetDirectoryName(script)!, relative);
    }
}

// 元数据只依赖模型的构造默认值，帮助和 Schema 不初始化图形环境，也不打开用户文件。
static class CliGuide
{
    public const int Quality = 95, PreviewEdge = 1600, TextWidth = 200, TextHeight = 60;
    const string Name = "lv6-remark-cli";
    static readonly string Version = typeof(CliGuide).Assembly.GetName().Version!.ToString(3);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    const string Output = "(-o NEW.ftif | --in-place)";
    const string Flat = "-o NEW.png|jpg|tif [--max-size N] [--quality N]";
    const string Export = "-o --dry-run --max-size --quality --json";
    const string Write = Export + " --export";
    const string Edit = Write + " --in-place";
    const string Id = " --id UUID ";
    const string SampleId = " --id 11111111-1111-4111-8111-111111111111 ";
    internal record Command(string Description, string Usage, string Options, string Example);
    internal static readonly Dictionary<string, Command> Commands = new()
    {
        ["list"] = new("列出标注、UUID 和画布，按从底到顶排列", "INPUT [--previous]", "--previous --json", "list project.ftif"),
        ["create"] = new("导入图像或复制工程", "INPUT -o NEW.ftif", Write, "create input.png -o project.ftif"),
        ["add"] = new("新增标注，返回自动分配的 UUID", "INPUT TYPE GEOMETRY [STYLE] " + Output, Edit + " --ref", "add input.png average --x 10 --y 20 --width 50 --height 30 -o masked.ftif"),
        ["update"] = new("只更改所给属性，保留 UUID 和层级", "INPUT" + Id + "[FIELDS] " + Output, Edit + " --id --type", "update project.ftif" + SampleId + "--visible false -o hidden.ftif"),
        ["move"] = new("按像素平移标注和附属点", "INPUT" + Id + "--dx X --dy Y " + Output, Edit + " --id --dx --dy", "move project.ftif" + SampleId + "--dx 5 --dy -2 -o moved.ftif"),
        ["reorder"] = new("调整绘制顺序", "INPUT" + Id + "(--position POS | --front | --back) " + Output, Edit + " --id --position --front --back", "reorder project.ftif" + SampleId + "--front -o top.ftif"),
        ["delete"] = new("删除一项标注", "INPUT" + Id + Output, Edit + " --id", "delete project.ftif" + SampleId + "-o removed.ftif"),
        ["apply"] = new("按顺序执行 JSON v1 脚本，一批提交一次", "INPUT --script FILE|- " + Output, Edit + " --script", "apply input.png --script operations.json -o result.ftif --export result.png"),
        ["restore"] = new("恢复上一版全部标注并重绘，再次原地恢复可切回", "INPUT.ftif " + Output, Edit, "restore project.ftif -o recovered.ftif"),
        ["preview"] = new($"导出预览，默认最长边 {PreviewEdge} 像素", "INPUT " + Flat, Export, "preview project.ftif -o small.png --max-size 800"),
        ["export"] = new("导出平面图，默认原尺寸，优先采用已验证成图", "INPUT " + Flat, Export, "export project.ftif -o result.jpg --quality 90")
    };

    internal record Field(string Kind, string Description, string? Flag = null);
    static readonly Dictionary<string, Field> Fields = new()
    {
        ["id"] = new("string", "已有标注的非零 UUID，用 list 查询"),
        ["ref"] = new("string", "新增标注的批内唯一非空名称，后续操作可用它替代 id"),
        ["type"] = new("string", "update 只可在 blur、pixelate、average 之间切换，均色要求矩形"),
        ["x"] = new("number", "左上角 X，编号用圆心 X"),
        ["y"] = new("number", "左上角 Y，编号用圆心 Y"),
        ["width"] = new("number", "宽度，正数"),
        ["height"] = new("number", "高度，正数"),
        ["from"] = new("point", "起点 X,Y，与 to 配对"),
        ["to"] = new("point", "终点 X,Y，与 from 配对"),
        ["points"] = new("points", "至少两个点的 JSON 数组，例如 '[[1,2],[3,4]]'"),
        ["color"] = new("string", "描边色，文字、气泡、编号用作文字色"),
        ["fill"] = new("string", "填充色，线条等开放图形可能无可见填充"),
        ["strokeWidth"] = new("number", "线宽 ≥ 0，别名 --stroke", "--stroke-width"),
        ["rotation"] = new("number", "旋转角度，单位为度"),
        ["visible"] = new("boolean", "是否显示，true 或 false"),
        ["locked"] = new("boolean", "是否锁定，解锁需单独执行 update --locked false"),
        ["ellipse"] = new("boolean", "是否使用椭圆效果区域"),
        ["amount"] = new("number", "正数，高斯半径、马赛克块大小或放大倍率（1 至 10）"),
        ["text"] = new("string", "文字内容，含空格时用引号包围"),
        ["fontSize"] = new("number", "字号，正数", "--font-size"),
        ["number"] = new("integer", "工程内唯一编号，1 至 2147483646"),
        ["source"] = new("point", "放大镜采样中心 X,Y，默认取区域中心"),
        ["tail"] = new("point", "气泡或编号尾端 X,Y"),
        ["dx"] = new("number", "水平位移，负数向左"),
        ["dy"] = new("number", "垂直位移，负数向上"),
        ["position"] = new("string", "front 顶层、back 底层，或从底层起的零基索引字符串")
    };
    static readonly Dictionary<string, Field> Options = new()
    {
        ["-o"] = new("path", "新文件路径，父目录需存在，不覆盖已有文件"),
        ["--in-place"] = new("switch", "原子替换可编辑 FTIF，与 -o 互斥，拒绝只读文件、链接和空批次"),
        ["--export"] = new("path", "提交工程后另存平面图，必须为新路径"),
        ["--dry-run"] = new("switch", "验证并合成，不写文件，可省略 -o"),
        ["--script"] = new("path", "JSON 文件，传 - 从标准输入读取 UTF-8"),
        ["--previous"] = new("switch", "只列出上一版标注，无历史时返回 2"),
        ["--max-size"] = new("integer", "平面输出最长边，正整数，需要指定导出路径"),
        ["--quality"] = new("integer", $"仅 JPEG，范围 1 至 100，默认 {Quality}"),
        ["--json"] = new("switch", "业务命令默认输出 JSON，帮助和版本可显式指定"),
        ["--front"] = new("switch", "等同 --position front"),
        ["--back"] = new("switch", "等同 --position back")
    };

    static string Flag(string key) => Fields[key].Flag ?? "--" + key;
    internal static string FieldName(string flag) => flag switch
    {
        "--stroke" => "strokeWidth",
        _ => Fields.FirstOrDefault(p => p.Value.Flag == flag).Key ?? flag[2..]
    };
    internal static string Kind(string key) => Fields.TryGetValue(key, out var f) ? f.Kind :
        throw new ArgumentException("Unknown option: --" + key);
    internal static bool IsSwitch(string key) => Options.TryGetValue(key, out var option) && option.Kind == "switch";

    internal record Shape(string Description, string Geometry, string Style, Func<Annotation> Create)
    {
        internal string[] Allowed => (Geometry switch
        {
            "points" => "points", "ends" => "from to", "center" => "x y", _ => "x y width height from to"
        } + " rotation visible locked " + Style).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
    const string Pen = "color fill strokeWidth";
    internal static readonly Dictionary<string, Shape> Shapes = new()
    {
        ["rectangle"] = new("矩形", "box", Pen, () => new RectangleAnnotation()),
        ["ellipse"] = new("椭圆", "box", Pen, () => new EllipseAnnotation()),
        ["line"] = new("直线，两端不能重合", "ends", Pen, () => new LineAnnotation()),
        ["arrow"] = new("箭头，从起点指向终点，两端不能重合", "ends", Pen, () => new ArrowAnnotation()),
        ["freehand"] = new("自由画", "points", Pen, () => new FreehandAnnotation()),
        ["text"] = new("文字，可省略宽高", "text", "color fill text fontSize", () => new TextAnnotation()),
        ["speechBalloon"] = new("气泡", "box", Pen + " text fontSize tail", () => new SpeechBalloonAnnotation()),
        ["number"] = new("编号，以字号控制大小", "center", "color fill number fontSize tail", () => new NumberAnnotation()),
        ["highlight"] = new("高亮", "box", "ellipse fill", () => new HighlightAnnotation()),
        ["blur"] = new("高斯模糊", "box", "ellipse amount", () => new BlurAnnotation()),
        ["pixelate"] = new("马赛克", "box", "ellipse amount", () => new PixelateAnnotation()),
        ["magnify"] = new("放大镜", "box", "ellipse amount source color strokeWidth", () => new MagnifyAnnotation()),
        ["average"] = new("均色，矩形内底图平均色，移动后重算，无强度参数", "box", "", () => new AverageAnnotation())
    };
    static readonly Dictionary<Type, string[]> Allowed = Shapes.Values.ToDictionary(s =>
    {
        var item = s.Create();
        (item as IDisposable)?.Dispose();
        return item.GetType();
    }, s => s.Allowed);
    internal static void CheckFields(Annotation item, JsonObject operation)
    {
        foreach (var field in operation)
            if (!Allowed[item.GetType()].Contains(field.Key))
                throw new ArgumentException($"Unsupported field {field.Key} for {item.GetType().Name}.");
    }

    static string[][] Geometry(string kind) => kind switch
    {
        "ends" => [["from", "to"]], "points" => [["points"]], "center" => [["x", "y"]],
        "text" => [["x", "y"], ["from", "to"]], _ => [["x", "y", "width", "height"], ["from", "to"]]
    };

    static JsonObject Defaults(Shape shape)
    {
        var a = shape.Create();
        var values = new JsonObject
        {
            ["visible"] = a.IsVisible, ["locked"] = a.IsLocked, ["rotation"] = a.RotationAngle,
            ["color"] = a.StrokeColor, ["fill"] = a.FillColor, ["strokeWidth"] = a.StrokeWidth
        };
        switch (a)
        {
            case TextAnnotation t:
                values["color"] = t.TextColor; values["fontSize"] = t.FontSize; values["text"] = t.Text;
                values["width"] = TextWidth; values["height"] = TextHeight; break;
            case SpeechBalloonAnnotation b:
                values["color"] = b.TextColor; values["fontSize"] = b.FontSize; values["text"] = b.Text; break;
            case NumberAnnotation n:
                values["color"] = n.TextColor; values["fontSize"] = n.FontSize; values["number"] = n.Number; break;
            case BaseEffectAnnotation e:
                values["amount"] = e.Amount; values["ellipse"] = e.IsEllipse; break;
        }
        (a as IDisposable)?.Dispose();
        foreach (string key in values.Select(pair => pair.Key).Where(key => !shape.Allowed.Contains(key)).ToList()) values.Remove(key);
        return values;
    }

    static string Example(string name, Shape shape, string? topic)
    {
        if (topic == "update")
        {
            string change = name switch
            {
                "number" => "--number 2", "text" or "speechBalloon" => "--text '修改说明'",
                "average" => "--width 60", "pixelate" or "blur" => "--amount 12",
                "magnify" => "--amount 3", "highlight" => "--fill '#80FFFF00'",
                _ => "--color '#ef4444'"
            };
            return $"{Name} update project.ftif{SampleId}{change} -o changed.ftif";
        }
        string geometry = shape.Geometry switch
        {
            "ends" => "--from 10,10 --to 80,60",
            "points" => "--points '[[10,10],[50,40],[90,20]]'",
            "center" => "--x 50 --y 45 --number 1",
            "text" => "--x 10 --y 20 --text '示例' --font-size 18",
            _ => "--x 10 --y 10 --width 80 --height 60"
        };
        if (name == "speechBalloon") geometry += " --text '说明' --font-size 14 --tail 95,82";
        return $"{Name} add input.png {name} {geometry} -o {name}.ftif";
    }

    static readonly JsonObject Script = new()
    {
        ["version"] = 1,
        ["operations"] = new JsonArray(
            new JsonObject { ["op"] = "add", ["type"] = "average", ["ref"] = "mask", ["x"] = 10, ["y"] = 12, ["width"] = 60, ["height"] = 32 },
            new JsonObject { ["op"] = "move", ["ref"] = "mask", ["dx"] = 4, ["dy"] = -2 })
    };
    static readonly string[] Rules =
    [
        "输入支持 FTIF、PNG、JPEG、BMP、TIFF。平面输出支持 .png、.jpg、.jpeg、.tif、.tiff。CLI 不读写 MTIF。",
        "路径含空格时加引号。示例使用 Bash 或 PowerShell，Windows 可运行 lv6-remark-cli.exe。示例 UUID 请替换为 list 返回的 id。",
        "坐标为原图像素，左上角为原点，向右和向下为正。点在命令行写 X,Y，在 JSON 写 [X,Y]。颜色可用 '#RRGGBB'、'#AARRGGBB' 或 transparent。",
        "新增时选一组完整几何参数，不能混用。效果框宽高至少 1 像素并与底图相交。更新可单改 x、y、width 或 height，from 和 to 必须一起提供。",
        "脚本字段区分大小写，禁止重复和未知字段。add 可设置批内 ref，其他操作只能选 id 或已创建的 ref。锁定后须先单独解锁。",
        "只读工程仅能预览和导出。检测到文件戳冲突时重新读取工程。若导出失败但 document 有值，工程已提交，不要重复执行修改。",
        "FTIF 含底图和至多一版旧标注。无历史时无法恢复。旧版重存或超过轨迹上限可能丢弃历史。隐私遮盖请核验后分发平面图。",
        "CLI 重绘使用随包字体，字形边缘可能因平台而异。预览和导出优先复用已验证的存盘成图。"
    ];
    static readonly Dictionary<int, string> Codes = new()
    {
        [0] = "成功，结果写 stdout", [1] = "读取、渲染或写入失败，错误写 stderr",
        [2] = "参数、操作或历史版本无效，错误写 stderr"
    };
    static readonly JsonObject Result = new()
    {
        ["stdout"] = new JsonObject
        {
            ["success"] = true, ["dryRun"] = "boolean", ["document"] = "已提交工程路径或 null", ["export"] = "平面图路径或 null",
            ["canvas"] = new JsonObject { ["width"] = "integer", ["height"] = "integer" }, ["annotationCount"] = "integer",
            ["refs"] = "批内名称到 UUID 的映射", ["annotations"] = "原生轨迹数组，含 $type 和 id，按绘制顺序排列",
            ["readOnly"] = "boolean", ["warnings"] = "string[]"
        },
        ["stderr"] = new JsonObject
        {
            ["success"] = false, ["code"] = "1 | 2", ["operationIndex"] = "从 0 开始，非单项错误为 null",
            ["document"] = "已提交路径或 null", ["error"] = "string"
        }
    };
    static readonly FtifLimits Limits = new();
    static readonly JsonObject Resources = new()
    {
        ["maxPixels"] = Limits.MaxPixels, ["maxAnnotations"] = Limits.MaxAnnotations, ["maxPoints"] = Limits.MaxPoints,
        ["maxTraceBytes"] = Limits.MaxTraceBytes, ["maxCoordinateMagnitude"] = 100000000
    };
    static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    // Schema 只描述静态约束，已有对象类型、锁定状态、画布交集等由实际文档校验。
    static JsonObject Schema()
    {
        var alternatives = new JsonArray();
        static JsonObject Required(string[] keys) => new() { ["required"] = Strings(keys) };
        var defs = new JsonObject
        {
            ["point"] = new JsonObject
            {
                ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2, ["items"] = new JsonObject { ["type"] = "number" }
            },
            ["op"] = new JsonObject { ["enum"] = Strings(["add", "update", "move", "delete", "reorder"]) }
        };
        foreach (var (key, field) in Fields)
        {
            var definition = field.Kind switch
            {
                "point" => new JsonObject { ["$ref"] = "#/$defs/point" },
                "points" => new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/point" }, ["minItems"] = 2
                },
                _ => new JsonObject { ["type"] = field.Kind }
            };
            definition["description"] = field.Description;
            switch (key)
            {
                case "type": definition["enum"] = Strings(Shapes.Keys); break;
                case "id": definition["format"] = "uuid"; break;
                case "ref": definition["minLength"] = 1; break;
                case "number": definition["minimum"] = 1; definition["maximum"] = int.MaxValue - 1; break;
                case "strokeWidth": definition["minimum"] = 0; break;
                case "width" or "height" or "amount" or "fontSize": definition["exclusiveMinimum"] = 0; break;
                case "position": definition["pattern"] = "^(front|back|[0-9]+)$"; break;
            }
            defs[key] = definition;
        }
        foreach (var (name, shape) in Shapes)
        {
            var properties = new JsonObject
            {
                ["op"] = new JsonObject { ["const"] = "add" }, ["type"] = new JsonObject { ["const"] = name }
            };
            if (name == "magnify")
                properties["amount"] = new JsonObject { ["minimum"] = 1, ["maximum"] = 10 };
            var branch = new JsonObject
            {
                ["properties"] = properties,
                ["required"] = Strings(["type"]),
                ["propertyNames"] = new JsonObject { ["enum"] = Strings(shape.Allowed.Concat(["op", "type", "ref"])) }
            };
            var groups = new JsonArray();
            foreach (var group in Geometry(shape.Geometry))
            {
                var rule = Required(group);
                if (shape.Geometry is "box" or "text")
                {
                    var keys = group[0] == "from" ? new[] { "x", "y", "width", "height" } : new[] { "from", "to" };
                    rule["not"] = new JsonObject
                    {
                        ["anyOf"] = new JsonArray(keys.Select(key => (JsonNode?)Required([key])).ToArray())
                    };
                }
                groups.Add((JsonNode)rule);
            }
            branch["oneOf"] = groups;
            alternatives.Add((JsonNode)branch);
        }
        foreach (string op in new[] { "update", "move", "delete", "reorder" })
        {
            string[] required = op switch { "move" => ["dx", "dy"], "reorder" => ["position"], _ => [] };
            var properties = new JsonObject { ["op"] = new JsonObject { ["const"] = op } };
            if (op == "update") properties["type"] = new JsonObject { ["enum"] = Strings(["blur", "pixelate", "average"]) };
            var allowed = op == "update" ? Shapes.Values.SelectMany(s => s.Allowed).Append("type").Distinct() : required;
            alternatives.Add((JsonNode)new JsonObject
            {
                ["properties"] = properties, ["required"] = Strings(required),
                ["propertyNames"] = new JsonObject { ["enum"] = Strings(allowed.Concat(["op", "id", "ref"])) },
                ["oneOf"] = new JsonArray((JsonNode)Required(["id"]), (JsonNode)Required(["ref"]))
            });
        }
        var fieldProperties = new JsonObject();
        foreach (string key in Fields.Keys.Prepend("op")) fieldProperties[key] = new JsonObject { ["$ref"] = "#/$defs/" + key };
        defs["operation"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = fieldProperties, ["required"] = Strings(["op"]),
            ["additionalProperties"] = false, ["oneOf"] = alternatives
        };
        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema", ["title"] = Name + " operations v1",
            ["description"] = "静态结构校验。引用、锁定、更新目标、资源上限和画布约束请使用 apply --dry-run 校验。",
            ["type"] = "object", ["required"] = Strings(["version", "operations"]), ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["version"] = new JsonObject { ["const"] = 1 },
                ["operations"] = new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/operation" }
                }
            },
            ["$defs"] = defs
        };
    }

    internal static bool Print(string[] args)
    {
        if (args.Length == 0) return false;
        bool help = args[0] is "help" or "--help" or "-h";
        if (!help && args[0] is not ("--schema" or "--version" or "-V" or "--json" or "--all") &&
            !(args.Length > 1 && args[1] is "--help" or "-h") &&
            !(args.Length > 2 && args[0] is "add" or "update" && args[2] is "--help" or "-h"))
            return false;
        var parts = args.ToList();
        bool json = parts.Remove("--json");
        if (parts is ["--version" or "-V"])
        {
            Console.WriteLine(json
                ? new JsonObject { ["name"] = Name, ["version"] = Version, ["protocolVersion"] = 1 }.ToJsonString(Json)
                : $"{Name} {Version}");
            return true;
        }
        if (parts is ["--schema"])
        {
            Console.WriteLine(Schema().ToJsonString(Json));
            return true;
        }
        bool all = parts.Remove("--all");
        if (!(parts.Remove("--help") || parts.Remove("-h") || (parts.FirstOrDefault() == "help" && parts.Remove("help"))))
            throw new ArgumentException("Expected --help, --version or --schema.");
        string? topic = parts.FirstOrDefault(), type = parts.ElementAtOrDefault(1);
        if (parts.Count > 2 || (topic != null && (!Commands.ContainsKey(topic) || all)) ||
            (type != null && (topic is not ("add" or "update") || !Shapes.ContainsKey(type))))
            throw new ArgumentException("Unknown help topic. Use --help, help COMMAND or help add TYPE.");
        var commands = Commands.Where(p => topic == null || topic == p.Key).ToDictionary();
        var shapes = Shapes.Where(p => (topic is null or "add" or "update" or "apply") && (type == null || p.Key == type)).ToDictionary();
        var flags = commands.Values.SelectMany(c => c.Options.Split(' ')).Distinct().ToDictionary(
            flag => flag, flag => Options.TryGetValue(flag, out var field) ? field : Fields[FieldName(flag)]);
        if (json)
        {
            var commandMap = new JsonObject();
            foreach (var (key, value) in commands)
                commandMap[key] = new JsonObject
                {
                    ["description"] = value.Description, ["usage"] = value.Usage,
                    ["options"] = Strings(value.Options.Split(' ')), ["example"] = Name + " " + value.Example
                };
            var optionMap = new JsonObject();
            foreach (var (flag, field) in flags)
                optionMap[flag] = new JsonObject { ["kind"] = field.Kind, ["description"] = field.Description, ["flag"] = field.Flag };
            var fieldMap = new JsonObject();
            foreach (var (key, field) in Fields)
                fieldMap[key] = new JsonObject { ["flag"] = Flag(key), ["kind"] = field.Kind, ["description"] = field.Description };
            var shapeMap = new JsonObject();
            foreach (var (key, shape) in shapes)
                shapeMap[key] = new JsonObject
                {
                    ["description"] = shape.Description,
                    ["requiredOnAdd"] = new JsonArray(Geometry(shape.Geometry).Select(group => (JsonNode?)Strings(group)).ToArray()),
                    ["allowedFields"] = Strings(shape.Allowed), ["defaults"] = Defaults(shape), ["example"] = Example(key, shape, topic)
                };
            var exitCodes = new JsonObject();
            foreach (var (code, meaning) in Codes) exitCodes[code.ToString()] = meaning;
            var guide = new JsonObject
            {
                ["name"] = Name, ["version"] = Version, ["helpVersion"] = 1, ["protocolVersion"] = 1, ["topic"] = topic, ["type"] = type,
                ["commands"] = commandMap, ["options"] = optionMap, ["fields"] = fieldMap, ["annotationTypes"] = shapeMap,
                ["defaults"] = new JsonObject { ["jpegQuality"] = Quality, ["previewMaxSize"] = PreviewEdge, ["exportSize"] = "original" },
                ["inputFormats"] = Strings(["ftif", "png", "jpg", "jpeg", "bmp", "tif", "tiff"]),
                ["flatFormats"] = Strings(["png", "jpg", "jpeg", "tif", "tiff"]),
                ["rules"] = Strings(Rules), ["limits"] = Resources, ["exitCodes"] = exitCodes, ["result"] = Result,
                ["aliases"] = new JsonObject
                {
                    ["--stroke"] = "--stroke-width", ["--front"] = "--position front", ["--back"] = "--position back"
                },
                ["mutuallyExclusive"] = new JsonArray(
                    (JsonNode)Strings(["-o", "--in-place"]), (JsonNode)Strings(["--front", "--back", "--position"])),
                ["scriptExample"] = Script, ["schema"] = topic is null or "apply" ? Schema() : null
            };
            Console.WriteLine(guide.ToJsonString(Json));
            return true;
        }

        Console.WriteLine($"{Name} {Version}  ·  无窗口图像标注  ·  JSON v1");
        if (topic == null)
        {
            Console.WriteLine($"用法  {Name} COMMAND INPUT [OPTIONS]\n");
            foreach (var (key, cmd) in commands) Console.WriteLine($"  {key,-10} {cmd.Description}\n             {cmd.Usage}");
            Console.WriteLine("\n快速开始");
            foreach (var key in new[] { "add", "list", "export" })
                Console.WriteLine("  " + Name + " " + Commands[key].Example.Replace("project.ftif", "masked.ftif"));
            Console.WriteLine("\n标注类型  " + string.Join(", ", Shapes.Keys));
            Console.WriteLine("""
                帮助导航
                  --help, -h             命令概览
                  help COMMAND           等同 COMMAND --help
                  add TYPE --help        类型参数，例如 add average --help
                  update TYPE --help     按目标类型查看可修改属性
                  --help --all           完整手册
                  --help --json          机器可读能力清单，也可加在分项帮助后
                  --schema               输出批处理 JSON Schema
                  --version, -V          版本号，可配合 --json
                """);
            Console.WriteLine("默认新建文件。编辑 FTIF 可用 --in-place 代替 -o，先用 --dry-run 预检。\n" + Rules[6]);
            if (!all) return true;
        }
        foreach (var (key, cmd) in commands)
        {
            Console.WriteLine($"\n{key}  {cmd.Description}\n  {Name} {key} {cmd.Usage}");
            if (all) Console.WriteLine($"  可用选项  {cmd.Options}");
            if (type == null) Console.WriteLine($"  示例  {Name} {cmd.Example}");
        }
        Console.WriteLine("\n选项");
        foreach (var (key, f) in flags)
            Console.WriteLine($"  {key,-16} {(f.Kind == "switch" ? "" : f.Kind),-8} {f.Description}");
        if (shapes.Count > 0)
        {
            Console.WriteLine("\n标注参数  TYPE 区分大小写。update 通过 --id 确定类型，无需再次指定 TYPE。");
            foreach (var (key, shape) in shapes)
            {
                Console.WriteLine($"\n  {key}  {shape.Description}");
                Console.WriteLine("    新增必填  " + string.Join(" 或 ", Geometry(shape.Geometry).Select(g => string.Join(" ", g.Select(Flag)))));
                Console.WriteLine("    支持字段  " + string.Join(" ", shape.Allowed.Select(Flag)));
                Console.WriteLine("    新增默认  " + Defaults(shape).ToJsonString(Json));
                Console.WriteLine("    " + Example(key, shape, topic));
            }
            Console.WriteLine("\n字段说明  命令行 / JSON");
            foreach (var k in shapes.Values.SelectMany(s => s.Allowed).Distinct())
                Console.WriteLine($"  {Flag(k),-16} {k,-12} {Fields[k].Kind,-8} {Fields[k].Description}");
        }
        if (topic is null or "apply")
        {
            if (topic == "apply")
                foreach (var action in new[] { "add", "update", "move", "delete", "reorder" })
                    Console.WriteLine($"  {action,-10} {Commands[action].Usage}");
            Console.WriteLine("\n批处理  --script FILE 或 --script -，支持 add、update、move、delete、reorder。");
            Console.WriteLine("  按对应命令的参数填写 op 和字段。add 用 type 指定类型，reorder 用 position。运行 --schema 取得完整约束。");
            Console.WriteLine(Script.ToJsonString(Json));
        }
        Console.WriteLine("\n规则");
        foreach (string rule in Rules) Console.WriteLine("  " + rule);
        Console.WriteLine($"  资源上限  {Limits.MaxPixels} 像素，{Limits.MaxAnnotations} 个标注，{Limits.MaxPoints} 个自由画点，轨迹 {Limits.MaxTraceBytes} 字节。坐标绝对值 ≤ 100000000。");
        Console.WriteLine("\n退出码与返回字段  业务命令每次返回一行 UTF-8 JSON");
        foreach (var (code, meaning) in Codes) Console.WriteLine($"  {code}  {meaning}");
        Console.WriteLine("  stdout  success, dryRun, document, export, canvas, annotationCount, refs, annotations, readOnly, warnings");
        Console.WriteLine("  stderr  success, code, operationIndex, document, error。operationIndex 从 0 开始，非单项错误为 null。");
        return true;
    }
}
