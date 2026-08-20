using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shokunin.Statecharts.Definition;

// Best-effort: recognizes simple `data.<identifier>` references only. Complex JMESPath
// (filters, functions, pipes) is not decomposed here; validate-on-write is the backstop.
public static partial class GuardPathScanner
{
    [GeneratedRegex(@"\bdata\.([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex DataField();

    public static IReadOnlyCollection<string> ReferencedDataFields(string? whenExpression)
    {
        if (string.IsNullOrWhiteSpace(whenExpression)) return [];
        return DataField().Matches(whenExpression).Select(m => m.Groups[1].Value).Distinct().ToArray();
    }
}
