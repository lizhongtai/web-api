using System.Text.Json;
using System.Text.Json.Serialization;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 把能力目录导出成 MCP 风格的能力声明（mcp.json / tool schema）。
///
/// ═══ 为什么要现在做 ═══
/// <see cref="AiCatalog"/> 已经具备 name / Desc / 参数枚举 / 角色四要素，
/// 缺的只是字段名对齐。今天导出一次，将来接微信 AI 或任何 MCP 客户端就是换皮，不是重写。
///
/// ═══ 单一源铁律 ═══
/// Catalog 是唯一真相，导出物是**产物**。禁止手改导出物 ——
/// 手改一次之后它就与运行时不一致了，而「声明与行为不一致」比没有声明更危险：
/// 外部调用方会按声明去用，然后拿到意料之外的结果。
/// </summary>
public static class AiManifestBuilder
{
    /// <summary>导出当前版本的完整声明（14 只读工具 + 30 动作）</summary>
    public static object Build()
    {
        var tools = AiCatalog.Tools.Select(t => new McpTool
        {
            Name = t.Name,
            Title = t.Title,
            Description = t.Desc,
            InputSchema = new McpInputSchema
            {
                Properties = t.Args.ToDictionary(
                    a => a.Name,
                    a => new McpProperty
                    {
                        Type = a.Type switch
                        {
                            "int" => "integer",
                            "date" => "string",
                            _ => "string"
                        },
                        Description = a.Desc,
                        Format = a.Type == "date" ? "date" : null
                    },
                    StringComparer.Ordinal),
                Required = t.Args.Where(a => a.Required).Select(a => a.Name).ToList()
            },
            Annotations = new McpAnnotations
            {
                ReadOnlyHint = true,
                DestructiveHint = false,
                Roles = t.Roles
            }
        }).ToList();

        var actions = AiCatalog.Todos.Select(t => new McpTool
        {
            Name = t.Code,
            Title = t.Title,
            Description = t.Desc,
            InputSchema = new McpInputSchema
            {
                Properties = t.RequiredFields.ToDictionary(
                    f => AiActionArgs.Canonical(f),
                    f => new McpProperty { Type = "string", Description = $"必填：{f}" },
                    StringComparer.Ordinal),
                Required = t.RequiredFields
                    .Select(AiActionArgs.Canonical)
                    .Where(k => k is not ("conclusion" or "remark" or "comment"))
                    .ToList()
            },
            Annotations = new McpAnnotations
            {
                ReadOnlyHint = false,
                // L1 也不是「破坏性」——真正的破坏性动作全部留在 L2（只跳转）
                DestructiveHint = false,
                Tier = t.Tier,
                Roles = t.Roles,
                Endpoint = t.Executable ? $"{t.Method} {t.Path}" : null,
                ConfirmationRequired = t.Tier == AiTier.Confirm
            }
        }).ToList();

        return new McpManifest
        {
            Name = "teacherhub-ai",
            Version = "1.0.0",
            Description = "教培管理系统的只读问答与写动作声明。只读工具直接返回卡片数据；" +
                          "写动作按 L0 免确认 / L1 确认后执行 / L2 仅跳转 三档，执行一律走既有业务端点。",
            ProtocolVersion = "2026-06-01",
            Tools = tools,
            Actions = actions
        };
    }

    public static string ToJson()
        => JsonSerializer.Serialize(Build(), new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    /* ───────────── 声明结构（字段名对齐 MCP 的 tools/list 形态） ───────────── */

    private sealed class McpManifest
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("protocolVersion")]
        public string ProtocolVersion { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("tools")]
        public List<McpTool> Tools { get; set; } = [];

        /// <summary>写动作单列一段：它们不是「工具调用」，而是「需要人确认的动作」</summary>
        [JsonPropertyName("actions")]
        public List<McpTool> Actions { get; set; } = [];
    }

    private sealed class McpTool
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("inputSchema")]
        public McpInputSchema InputSchema { get; set; } = new();

        [JsonPropertyName("annotations")]
        public McpAnnotations Annotations { get; set; } = new();
    }

    private sealed class McpInputSchema
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "object";

        [JsonPropertyName("properties")]
        public Dictionary<string, McpProperty> Properties { get; set; } = [];

        [JsonPropertyName("required")]
        public List<string> Required { get; set; } = [];
    }

    private sealed class McpProperty
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "string";

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("format")]
        public string? Format { get; set; }
    }

    private sealed class McpAnnotations
    {
        [JsonPropertyName("readOnlyHint")]
        public bool ReadOnlyHint { get; set; }

        [JsonPropertyName("destructiveHint")]
        public bool DestructiveHint { get; set; }

        [JsonPropertyName("tier")]
        public string? Tier { get; set; }

        [JsonPropertyName("confirmationRequired")]
        public bool? ConfirmationRequired { get; set; }

        [JsonPropertyName("endpoint")]
        public string? Endpoint { get; set; }

        [JsonPropertyName("roles")]
        public string[] Roles { get; set; } = [];
    }
}
