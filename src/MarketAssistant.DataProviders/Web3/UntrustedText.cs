using System.Globalization;
using System.Text.Json.Serialization;

namespace MarketAssistant.DataProviders.Web3;

/// <summary>
/// 链上自报文本（代币名称、符号）的清洗。这类文本可被任意构造，常见有夹带换行与“指令”的垃圾币名称，
/// 进入提示词与界面之前须一次性压成单行并限长。
/// </summary>
public static class UntrustedText
{
    public const int MaxLength = 32;

    /// <summary>去除控制字符与不可见格式字符（零宽、方向控制），空白折叠为单个空格，超长截断并以 … 结尾。</summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, MaxLength + 1));
        var pendingSpace = false;
        foreach (var character in text)
        {
            var category = char.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Format)
            {
                continue;
            }

            if (char.IsWhiteSpace(character) || category is UnicodeCategory.Control)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        if (builder.Length <= MaxLength)
        {
            return builder.ToString();
        }

        // 截断点不能落在代理对中间，否则留下半个字符
        var end = char.IsHighSurrogate(builder[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return builder.ToString(0, end) + "…";
    }
}

/// <summary>反序列化时对字符串属性执行 <see cref="UntrustedText.Sanitize"/>；JSON null 也归一为空串。</summary>
public sealed class UntrustedTextConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        UntrustedText.Sanitize(reader.GetString());

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
