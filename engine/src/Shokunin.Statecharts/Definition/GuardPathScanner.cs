using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shokunin.Statecharts.Definition;

// Extracts the `data.<field>` references out of a guard expression so StatechartLoader can check
// them against dataSchema.properties at load time -- catching a typo like `data.riskLevl` as a
// load failure instead of a silent runtime misroute (the guard just never matches, and the
// transition falls through to whatever default is next in line).
//
// BEST-EFFORT by necessity: arbitrary JMESPath (filters, pipes, functions) can't be statically
// decomposed into the fields it touches without effectively re-implementing a JMESPath parser.
// This regex recognizes simple `data.<identifier>` references only -- it undercounts on cleverer
// expressions, it never overcounts. Whatever it misses, DataSchemaValidator (validate-on-write)
// is the backstop that still catches at runtime.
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
