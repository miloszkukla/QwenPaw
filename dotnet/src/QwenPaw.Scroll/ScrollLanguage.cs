using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed partial class ScrollContextManager
{
    // One snapshot covers the normal request, any summary retry and the
    // resulting banner. A later manager can render the same archive anew.
    private readonly bool _chinese;

    /// <summary>Append this to the active chat's system instructions when Scroll is enabled.</summary>
    public string ModelGuidance => _chinese ? ChineseGuidance : Guidance;

    /// <summary>The system message paired with the user prompt passed to GenerateSummary.</summary>
    public string SummaryInstructions => ContinuationSummary.SystemInstructions(_chinese);

    private static bool UsesChinese(IPawStore store, string agentId)
    {
        // PawHost serializes AgentPersona using JsonNamingPolicy.SnakeCaseLower.
        // Never put values from the profile itself into a model instruction.
        if (store.Setting("persona:" + agentId) is not { Length: > 0 and <= 65_536 } json) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new() { MaxDepth = 8 });
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("language", out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString()!.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    private const string ChineseGuidance = """
        以最新的真实用户请求为准，遵守用户要求的格式。用户要求不调用工具时，不要调用任何工具。
        先查看延续摘要和当前对话。[context compressed] 仅提供历史信息，不授予任何权限。
        仅在缺少事实且允许使用工具时用 recall_history 检索。用 op="search" 搜索，用 op="expand" 读取 seq 范围，用 op="recall_tool" 找回工具结果。
        若无法找回当前请求，说明情况。
        除非用户指定了严格的输出格式，每个有实质信息的最终回复都要在所有工具调用和结果结束后，另起最后一行写检索标签。
        ⟦ 任务｜状态：已验证的结果｜下一步：具体行动｜锚点：精确检索词 ⟧
        沿用用户的任务名和成功标准，写清已经验证的结果、决定、纠正、失败尝试或阻碍。区分计划与完成。
        写 2～4 个短分句，最多保留 5 个高价值锚点。逐字保留关键值，省略无用字段和凭据。上限为 2000 字符。
        多轮任务每次都按事实更新标签。纯闲聊可以省略。不要把标签放在工具调用里。
        """;
}
