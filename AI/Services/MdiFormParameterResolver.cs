using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AI.Services;

/// <summary>사용자 문장에서 업무 식별자를 검증하고, 같은 채팅 세션의 직전 조회 조건을 보완합니다.</summary>
internal static partial class MdiFormParameterResolver
{
    [GeneratedRegex(@"(?<![가-힣A-Za-z0-9])(?<value>[가-힣A-Za-z0-9_-]+?점)(?=(?:으로|에서|은|는|을|를|이|가)?(?:\s|,|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StoreNamePattern();

    [GeneratedRegex(@"거래\s*(?:(?:일련\s*)?번호\s*(?:는|을|를|이|가)?\s*[:#]?\s*)?(?<value>\d+)\s*(?:번|호)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransactionLabelFirstPattern();

    [GeneratedRegex(@"(?<value>\d+)\s*(?:번째|번|호)?\s*거래(?:\s*(?:내역|조회))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransactionNumberFirstPattern();

    [GeneratedRegex(@"(?:POS|포스|단말기)\s*(?:번호|No\.?|#)?\s*[:#]?\s*(?<value>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PosLabelFirstPattern();

    [GeneratedRegex(@"(?<value>\d+)\s*(?:번\s*)?(?:POS|포스|단말기)(?:\s*번호)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PosNumberFirstPattern();

    public static JsonObject Resolve(string prompt, JsonObject proposed, JsonObject previous, out string[] missing, out string[] reused)
    {
        var result = new JsonObject();
        var missingFields = new List<string>();
        var reusedFields = new List<string>();
        var storeValues = StoreNamePattern().Matches(prompt).Select(match => match.Groups["value"].Value).ToArray();
        var transactionValues = PreferredValues(TransactionLabelFirstPattern(), TransactionNumberFirstPattern(), prompt).ToArray();
        var posValues = PreferredValues(PosLabelFirstPattern(), PosNumberFirstPattern(), prompt).ToArray();

        ResolveField("storeName", storeValues, "storeName", reservedValues: []);
        ResolveField("transactionNo", transactionValues, "transactionNo", reservedValues: posValues);
        ResolveField("posNo", posValues, "posNo", reservedValues: transactionValues);
        missing = missingFields.ToArray();
        reused = reusedFields.ToArray();
        return result;

        void ResolveField(string field, IEnumerable<string> explicitValues, string previousField, IEnumerable<string> reservedValues)
        {
            var uniqueValues = explicitValues.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (uniqueValues.Length == 1)
            {
                result[field] = uniqueValues[0];
                return;
            }
            if (uniqueValues.Length > 1)
            {
                missingFields.Add(FieldLabel(field) + "(여러 값이 있어 선택 필요)");
                return;
            }

            var proposedValue = proposed[field]?.GetValue<string>();
            var reserved = reservedValues.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(proposedValue) && AppearsInPrompt(proposedValue, prompt) &&
                !reserved.Contains(proposedValue))
            {
                result[field] = proposedValue;
                return;
            }

            var previousValue = previous[previousField]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(previousValue) && !reserved.Contains(previousValue))
            {
                result[field] = previousValue;
                reusedFields.Add(FieldLabel(field));
                return;
            }

            missingFields.Add(FieldLabel(field));
        }
    }

    private static bool AppearsInPrompt(string value, string prompt)
    {
        var normalizedValue = Normalize(value);
        if (normalizedValue.Length == 0) return false;
        if (normalizedValue.All(char.IsDigit))
            return Regex.Matches(prompt, @"\d+").Cast<Match>().Any(match => match.Value == normalizedValue);
        return Normalize(prompt).Contains(normalizedValue, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> PreferredValues(Regex labelFirst, Regex numberFirst, string prompt)
    {
        var labelFirstValues = labelFirst.Matches(prompt).Select(match => match.Groups["value"].Value).ToArray();
        return labelFirstValues.Length > 0
            ? labelFirstValues
            : numberFirst.Matches(prompt).Select(match => match.Groups["value"].Value);
    }

    private static string Normalize(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));

    private static string FieldLabel(string field) => field switch
    {
        "storeName" => "점포명",
        "transactionNo" => "거래번호",
        "posNo" => "POS 번호",
        _ => field
    };
}
