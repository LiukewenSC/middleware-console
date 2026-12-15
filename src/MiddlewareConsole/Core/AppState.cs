using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiddlewareConsole.Core;

/// <summary>app\state.json：根路径快照 + 组件登记。原子写入，可由目录扫描重建。</summary>
public sealed class AppState
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    public string? RootPath { get; set; }
    public Dictionary<string, ComponentRegistration> Components { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore] public bool IsCorrupt { get; set; }
    [JsonIgnore] public bool SchemaTooNew { get; set; }
    [JsonIgnore] public string? CorruptReason { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string StateFile(RootContext root) => Path.Combine(root.AppDir, "state.json");

    public static AppState Load(RootContext root)
    {
        var path = StateFile(root);
        if (!File.Exists(path)) return new AppState();
        var json = "";
        try
        {
            json = File.ReadAllText(path, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<AppState>(json, JsonOptions);
            if (state is null) throw new JsonException("state.json 内容为空");
            if (state.Schema > CurrentSchema)
            {
                // 未来 schema：只读保护，绝不覆盖原文件，等待更高版本程序处理。
                state.SchemaTooNew = true;
                state.CorruptReason = $"state.json schema={state.Schema} 高于支持的 {CurrentSchema}";
            }
            state.Components ??= new Dictionary<string, ComponentRegistration>(StringComparer.OrdinalIgnoreCase);
            return state;
        }
        catch (Exception ex)
        {
            // 反序列化失败也可能是未来版本改了结构（如 components 类型变更）：
            // 先嗅探 schema 数值，高于当前版本仍按 SchemaTooNew 保护，绝不覆盖。
            var sniffed = SniffSchema(json);
            if (sniffed is int schema && schema > CurrentSchema)
            {
                return new AppState
                {
                    Schema = schema,
                    SchemaTooNew = true,
                    CorruptReason = $"state.json schema={schema} 高于支持的 {CurrentSchema}（结构不兼容，已保护原文件）",
                };
            }
            // 真损坏：留一份 .corrupt.bak 再让扫描重建，避免原文件无声消失无法排查。
            try { File.Copy(path, path + ".corrupt.bak", overwrite: true); } catch { }
            return new AppState { IsCorrupt = true, CorruptReason = ex.Message };
        }
    }

    private static int? SniffSchema(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("schema") && prop.Value.TryGetInt32(out var v)) return v;
            }
        }
        catch { }
        return null;
    }

    public void Save(RootContext root)
    {
        if (SchemaTooNew)
            throw new InvalidOperationException(
                $"state.json schema={Schema} 高于当前支持的 {CurrentSchema}，拒绝覆盖该文件");
        Schema = CurrentSchema;
        var json = JsonSerializer.Serialize(this, JsonOptions);
        AtomicFile.WriteText(StateFile(root), json, new UTF8Encoding(false));
    }
}

public sealed class ComponentRegistration
{
    public string? Version { get; set; }
    /// <summary>adopted（接管现有）/ download / local / embedded-catalog</summary>
    public string? Source { get; set; }
    public bool Verified { get; set; }
    public bool NeedsRepair { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>app\ui-settings.json：窗口与界面偏好（运行时本地文件）。</summary>
public sealed class UiSettings
{
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public int SelectedTab { get; set; }
    public string? SelectedComponent { get; set; }
    /// <summary>关闭窗口时：true 隐藏到托盘，false 直接退出。</summary>
    public bool CloseToTray { get; set; } = true;
    public bool FirstRunHintShown { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string SettingsFile(RootContext root) => Path.Combine(root.AppDir, "ui-settings.json");

    public static UiSettings Load(RootContext root)
    {
        try
        {
            var path = SettingsFile(root);
            if (!File.Exists(path)) return new UiSettings();
            return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(path, Encoding.UTF8), JsonOptions)
                   ?? new UiSettings();
        }
        catch { return new UiSettings(); }
    }

    public void Save(RootContext root)
    {
        try
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            AtomicFile.WriteText(SettingsFile(root), json, new UTF8Encoding(false));
        }
        catch { /* 设置保存失败不阻断退出 */ }
    }
}
