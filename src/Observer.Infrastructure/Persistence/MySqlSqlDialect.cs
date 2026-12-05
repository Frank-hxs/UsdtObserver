namespace Observer.Infrastructure;

public enum MySqlAffectedRowsStrategy { Native, NormalizeSingleUpsert, ConditionalAppliedFlag }

public sealed record MySqlSqlPlan(string CommandText, MySqlAffectedRowsStrategy AffectedRowsStrategy);

/// <summary>
/// Translates the application's bounded runtime SQL vocabulary. Schema setup and old-database migrations
/// have separate implementations; this planner never translates their DDL or SQLite pragmas.
/// MySQL sessions must enable PIPES_AS_CONCAT, AllowUserVariables and UseAffectedRows.
/// </summary>
public static class MySqlSqlDialect
{
    private enum Kind { Word, Quoted, Parameter, Symbol }
    private sealed record Token(string Text, Kind Kind = Kind.Word);
    private static readonly IReadOnlyDictionary<string, string> NoOpKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Monitors"] = "Id", ["Events"] = "EventKey", ["ObservedAddresses"] = "Address", ["Notifications"] = "DedupKey",
        ["Settings"] = "Key", ["ScannedBlocks"] = "MonitorId", ["NotificationHistory"] = "Id", ["RiskEvidence"] = "Id",
        ["AnalysisStatus"] = "MonitorId", ["CaptureStreams"] = "Id", ["CaptureBindings"] = "WatchId", ["NodeConnections"] = "Chain",
        ["WatchNotificationStarts"] = "WatchId", ["TransferAlerts"] = "WatchId", ["FollowCursors"] = "WatchId",
        ["FollowLinks"] = "WatchId", ["AddressScopes"] = "Id", ["AddressBindings"] = "WatchId", ["AddressJobs"] = "ScopeId",
        ["AddressStaging"] = "ScopeId", ["CObservations"] = "WatchId", ["CObservationCoverage"] = "ObservationId",
        ["RecentAddressScopes"] = "ScopeId", ["ClearedAlertKeys"] = "WatchId", ["WatchSelections"] = "WatchId",
        ["OwnWallets"] = "Id", ["OwnWalletCatalogMetadata"] = "Singleton", ["VaultCatalogSync"] = "Singleton"
    };
    private static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    { "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "JOIN", "LEFT", "RIGHT", "INNER", "CROSS", "ON", "FOR", "SET", "WINDOW", "RETURNING" };
    private static readonly IReadOnlyDictionary<string, string> ConflictTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Events"] = "EventKey", ["Settings"] = "Key", ["ScannedBlocks"] = "MonitorId,Height", ["AddressScopes"] = "Id",
        ["AddressBindings"] = "WatchId", ["AddressStaging"] = "ScopeId,EventKey", ["CObservations"] = "WatchId,SecondKey",
        ["CObservationCoverage"] = "ObservationId,ScopeId", ["TransferAlerts"] = "WatchId,EventKey", ["FollowLinks"] = "WatchId,FirstKey",
        ["RecentAddressScopes"] = "ScopeId", ["AnalysisStatus"] = "MonitorId", ["NodeConnections"] = "Chain", ["VaultCatalogSync"] = "Singleton",
        ["OwnWalletCatalogMetadata"] = "Singleton"
    };

    public static MySqlSqlPlan GetPlan(string rawSql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawSql);
        var statements = Split(Tokenize(rawSql), ";");
        if (statements.Count == 0) throw Unsupported("Empty SQL");
        var output = new List<string>();
        var strategy = MySqlAffectedRowsStrategy.Native;
        foreach (var statement in statements)
        {
            ValidateRuntime(statement);
            var tokens = RewriteExpressions(statement);
            RewriteSelfMutation(tokens);
            RewriteGrouping(tokens);
            var plan = RewriteInsert(tokens);
            if (plan.AffectedRowsStrategy == MySqlAffectedRowsStrategy.ConditionalAppliedFlag && statements.Count != 1)
                throw Unsupported("Conditional upserts must be standalone commands");
            if (statements.Count == 1) strategy = plan.AffectedRowsStrategy;
            output.Add(plan.CommandText);
        }
        return new(string.Join("; ", output), strategy);
    }

    private static void ValidateRuntime(List<Token> tokens)
    {
        if (tokens.Count == 0 || !new[] { "SELECT", "WITH", "INSERT", "UPDATE", "DELETE" }.Contains(Name(tokens[0]), StringComparer.OrdinalIgnoreCase))
            throw Unsupported("Only runtime SELECT/INSERT/UPDATE/DELETE statements are supported");
        foreach (var token in tokens.Where(token => token.Kind == Kind.Word))
            if (new[] { "PRAGMA", "GLOB", "RETURNING", "REPLACE", "VACUUM", "ATTACH", "DETACH", "sqlite_schema", "sqlite_master", "sqlite_sequence", "INDEXED", "REGEXP", "randomblob", "strftime", "julianday", "total_changes", "changes" }
                .Contains(Name(token), StringComparer.OrdinalIgnoreCase)) throw Unsupported("Unsupported runtime construct: " + Name(token));
        if (tokens.Any(token => Is(token, "ON")) && FindSequence(tokens, "ON", "DUPLICATE", "KEY") >= 0)
            throw Unsupported("The planner accepts source business SQL, not already translated upserts");
    }

    private static List<Token> RewriteExpressions(List<Token> source)
    {
        var result = new List<Token>();
        for (var index = 0; index < source.Count; index++)
        {
            var token = source[index];
            if (token.Kind == Kind.Parameter)
            {
                result.Add(token.Text[0] == '$' ? token with { Text = "@" + token.Text[1..] } : token);
                continue;
            }
            if (token.Kind == Kind.Word && index + 1 < source.Count && source[index + 1].Text == "(")
            {
                var end = Matching(source, index + 1);
                var inner = source.GetRange(index + 2, end - index - 2);
                if (Is(token, "json_extract"))
                {
                    var args = Split(inner, ",");
                    if (args.Count != 2) throw Unsupported("json_extract requires exactly two arguments");
                    var document = Render(RewriteExpressions(args[0]));
                    var path = RewriteExpressions(args[1]);
                    string jsonPath;
                    if (path.Count >= 3 && path[0].Text == "'$.'" && path[1].Text == "||")
                        jsonPath = "CONCAT('$.',JSON_QUOTE(" + Render(path.GetRange(2, path.Count - 2)) + "))";
                    else jsonPath = Render(path);
                    var expression = "JSON_EXTRACT(" + document + "," + jsonPath + ")";
                    result.Add(Raw("(CASE JSON_TYPE(" + expression + ") WHEN 'BOOLEAN' THEN IF(JSON_UNQUOTE(" + expression + ")='true',1,0) WHEN 'NULL' THEN NULL ELSE JSON_UNQUOTE(" + expression + ") END)"));
                    index = end;
                    continue;
                }
                if (Is(token, "json_each"))
                {
                    var args = Split(inner, ",");
                    if (args.Count != 1) throw Unsupported("Only one-argument integer json_each is supported");
                    result.Add(Raw("JSON_TABLE(" + Render(RewriteExpressions(args[0])) + ",'$[*]' COLUMNS(value BIGINT PATH '$')) AS __observer_json"));
                    index = end;
                    continue;
                }
                var rewritten = RewriteExpressions(inner);
                var function = Is(token, "last_insert_rowid") ? "LAST_INSERT_ID" : token.Text;
                if ((Is(token, "MAX") || Is(token, "MIN")) && Split(inner, ",").Count > 1)
                    function = Is(token, "MAX") ? "GREATEST" : "LEAST";
                if (Is(token, "CAST"))
                {
                    for (var i = 1; i < rewritten.Count; i++)
                        if (Is(rewritten[i - 1], "AS") && Is(rewritten[i], "INTEGER")) rewritten[i] = new("SIGNED");
                }
                result.Add(new(function, token.Kind)); result.Add(new("(", Kind.Symbol));
                result.AddRange(rewritten); result.Add(new(")", Kind.Symbol));
                index = end;
                continue;
            }
            result.Add(token.Kind == Kind.Word && Is(token, "Key") ? new("`Key`", Kind.Quoted) : token);
        }
        AddDerivedAliases(result);
        return result;
    }

    private static void AddDerivedAliases(List<Token> tokens)
    {
        var serial = 0;
        for (var index = tokens.Count - 3; index >= 0; index--)
        {
            if (!Is(tokens[index], "FROM") || tokens[index + 1].Text != "(" ||
                !(Is(tokens[index + 2], "SELECT") || Is(tokens[index + 2], "WITH"))) continue;
            var end = Matching(tokens, index + 1);
            var next = end + 1;
            if (next >= tokens.Count || tokens[next].Text is ")" or "," || ClauseWords.Contains(Name(tokens[next])))
                tokens.InsertRange(next, [new("AS"), new("__observer_derived" + serial++)]);
        }
    }

    private static void RewriteSelfMutation(List<Token> tokens)
    {
        var windows = Starts(tokens, "DELETE", "FROM", "AddressWindows");
        var follow = Starts(tokens, "UPDATE", "FollowLinks") && FindSequence(tokens, "SET", "State", "=") >= 0;
        if (!windows && !follow) return;
        var target = windows ? "AddressWindows" : "FollowLinks";
        for (var i = 0; i + 2 < tokens.Count; i++)
        {
            if (tokens[i].Text != "(" || !Is(tokens[i + 1], "SELECT")) continue;
            var end = Matching(tokens, i);
            var query = tokens.GetRange(i + 1, end - i - 1);
            if (FindSequence(query, "FROM", target) < 0 || FindTop(query, "LIMIT") < 0) continue;
            var alias = windows ? "__observer_kept_windows" : "__observer_follow_target";
            var wrapped = Tokenize("SELECT Id FROM (" + Render(query) + ") AS " + alias);
            tokens.RemoveRange(i + 1, end - i - 1); tokens.InsertRange(i + 1, wrapped);
            return;
        }
    }

    private static void RewriteGrouping(List<Token> tokens)
    {
        var group = FindTop(tokens, "GROUP", "BY");
        if (group < 0) return;
        var order = FindTop(tokens, "ORDER", "BY", group + 2);
        var limit = FindTop(tokens, "LIMIT", start: group + 2);
        var conflict = FindTop(tokens, "ON", "CONFLICT", group + 2);
        var groupEnd = First(tokens.Count, order, limit, conflict);
        var keys = Compact(tokens.GetRange(group + 2, groupEnd - group - 2));
        if (keys.Equals("s.Id", StringComparison.OrdinalIgnoreCase))
        {
            if (FindSequence(tokens, "LEFT", "JOIN", "RecentAddressScopes", "r") < 0 ||
                !(FindSequence(tokens, "FROM", "CObservations", "o") >= 0 || FindSequence(tokens, "FROM", "FollowLinks", "l") >= 0))
                throw Unsupported("Unreviewed scope GROUP BY query");
            var expanded = Tokenize("s.Id,s.DataId,s.Address,s.StartBlock,s.NextAttemptUtc,s.LastPageUtc,r.LastCheckedUtc");
            tokens.RemoveRange(group + 2, groupEnd - group - 2); tokens.InsertRange(group + 2, expanded);
            return;
        }
        if (!keys.Equals("l.WatchId,e.EventKey", StringComparison.OrdinalIgnoreCase))
            throw Unsupported("Unreviewed GROUP BY shape");
        if (!(Starts(tokens, "INSERT", "INTO", "CObservations") || Starts(tokens, "INSERT", "INTO", "TransferAlerts")))
            throw Unsupported("Unreviewed grouped insert");

        var select = FindTop(tokens, "SELECT");
        var from = FindTop(tokens, "FROM", start: select + 1);
        if (select < 0 || from < 0) throw Unsupported("Grouped insert is missing SELECT/FROM");
        var projections = Split(tokens.GetRange(select + 1, from - select - 1), ",");
        var aliases = projections.Select((_, i) => "__observer_c" + i).ToArray();
        var inner = projections.Select((value, i) => Render(value) + " AS " + aliases[i]).ToList();
        var outerOrder = "";
        if (order >= 0)
        {
            var end = First(tokens.Count, limit, conflict);
            var orders = Split(tokens.GetRange(order + 2, end - order - 2), ",");
            List<string> ordering = [];
            for (var i = 0; i < orders.Count; i++)
            {
                var item = orders[i]; var direction = "";
                if (Is(item[^1], "ASC") || Is(item[^1], "DESC")) { direction = " " + item[^1].Text; item = item.GetRange(0, item.Count - 1); }
                inner.Add(Render(item) + " AS __observer_o" + i); ordering.Add("__observer_o" + i + direction);
            }
            outerOrder = " ORDER BY " + string.Join(',', ordering);
        }
        inner.Add("ROW_NUMBER() OVER(PARTITION BY l.WatchId,e.EventKey ORDER BY l.FirstUtc DESC,l.Id DESC) AS __observer_rank");
        var outerLimit = limit < 0 ? "" : " " + Render(tokens.GetRange(limit, First(tokens.Count, conflict) - limit));
        var rewritten = Render(tokens.GetRange(0, select)) + " SELECT " + string.Join(',', aliases) + " FROM(SELECT " +
            string.Join(',', inner) + " " + Render(tokens.GetRange(from, group - from)) + ") AS __observer_ranked WHERE __observer_rank=1" + outerOrder + outerLimit;
        if (conflict >= 0) rewritten += " " + Render(tokens.GetRange(conflict, tokens.Count - conflict));
        tokens.Clear(); tokens.AddRange(Tokenize(rewritten));
    }

    private static MySqlSqlPlan RewriteInsert(List<Token> tokens)
    {
        if (!Is(tokens[0], "INSERT")) return new(Render(tokens), MySqlAffectedRowsStrategy.Native);
        var ignore = tokens.Count > 2 && Is(tokens[1], "OR") && Is(tokens[2], "IGNORE");
        if (ignore) tokens.RemoveRange(1, 2);
        if (tokens.Count < 3 || !Is(tokens[1], "INTO")) throw Unsupported("INSERT must name a target table");
        var table = Name(tokens[2]);
        var conflict = FindTop(tokens, "ON", "CONFLICT");
        if (conflict < 0 && !ignore) return new(Render(tokens), MySqlAffectedRowsStrategy.Native);
        if (!NoOpKeys.TryGetValue(table, out var key)) throw Unsupported("Unreviewed upsert target: " + table);
        var source = conflict < 0 ? tokens.ToList() : tokens.GetRange(0, conflict);
        if (ignore) return new(Render(source) + " ON DUPLICATE KEY UPDATE " + Quote(key) + "=" + table + "." + Quote(key), MySqlAffectedRowsStrategy.Native);
        var next = conflict + 2;
        if (next < tokens.Count && tokens[next].Text == "(")
        {
            var closing = Matching(tokens, next);
            var target = string.Join(',', tokens.GetRange(next + 1, closing - next - 1).Where(token => token.Text != ",").Select(Name));
            if (!ConflictTargets.TryGetValue(table, out var expected) || !target.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw Unsupported("Unreviewed conflict target for " + table);
            next = closing + 1;
        }
        if (next + 1 >= tokens.Count || !Is(tokens[next], "DO")) throw Unsupported("Invalid source upsert");
        if (Is(tokens[next + 1], "NOTHING"))
        {
            if (next + 2 != tokens.Count) throw Unsupported("Unexpected trailing DO NOTHING clause");
            return new(Render(source) + " ON DUPLICATE KEY UPDATE " + Quote(key) + "=" + table + "." + Quote(key), MySqlAffectedRowsStrategy.Native);
        }
        if (next + 2 >= tokens.Count || !Is(tokens[next + 1], "UPDATE") || !Is(tokens[next + 2], "SET")) throw Unsupported("Invalid source upsert action");
        var where = FindTop(tokens, "WHERE", start: next + 3);
        var assignments = Split(tokens.GetRange(next + 3, (where < 0 ? tokens.Count : where) - next - 3), ",")
            .Select(ReadAssignment).ToList();
        if (assignments.Count == 0) throw Unsupported("Upsert has no assignments");
        if (table.Equals("AddressBindings", StringComparison.OrdinalIgnoreCase))
        {
            // SQLite evaluates all RHS expressions against the old row; MySQL assigns left-to-right.
            assignments = assignments.OrderBy(pair => pair.Column.Equals("ScopeId", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ToList();
        }
        var prefix = Render(source) + " ON DUPLICATE KEY UPDATE ";
        if (where < 0)
        {
            var singleValues = FindTop(source, "VALUES") >= 0 && FindTop(source, "SELECT") < 0;
            if (singleValues)
            {
                var values = FindTop(source, "VALUES");
                if (values + 1 >= source.Count || source[values + 1].Text != "(" || Matching(source, values + 1) != source.Count - 1)
                    throw Unsupported("Multi-row VALUES upserts need an explicit affected-row contract");
            }
            return new(prefix + string.Join(',', assignments.Select(pair => Quote(pair.Column) + "=" + Excluded(pair.Expression))),
                singleValues ? MySqlAffectedRowsStrategy.NormalizeSingleUpsert : MySqlAffectedRowsStrategy.Native);
        }
        if (!new[] { "AddressStaging", "Events", "ScannedBlocks" }.Contains(table, StringComparer.OrdinalIgnoreCase))
            throw Unsupported("Conditional upsert target has not been reviewed");
        var condition = Excluded(tokens.GetRange(where + 1, tokens.Count - where - 1));
        var update = assignments.Select((pair, index) => Quote(pair.Column) + "=IF(" +
            (index == 0 ? "(@observer_applied:=IF(" + condition + ",1,0))" : "@observer_applied") + "," +
            Excluded(pair.Expression) + "," + table + "." + Quote(pair.Column) + ")");
        return new("SET @observer_applied=1; " + prefix + string.Join(',', update) + "; SELECT @observer_applied AS __observer_applied",
            MySqlAffectedRowsStrategy.ConditionalAppliedFlag);
    }

    private static (string Column, List<Token> Expression) ReadAssignment(List<Token> value)
    {
        if (value.Count < 3 || value[1].Text != "=" || value[0].Kind is not (Kind.Word or Kind.Quoted))
            throw Unsupported("Unsupported upsert assignment");
        return (Name(value[0]), value.GetRange(2, value.Count - 2));
    }

    private static string Excluded(List<Token> expression)
    {
        var result = new List<Token>();
        for (var i = 0; i < expression.Count; i++)
        {
            if (i + 2 < expression.Count && Is(expression[i], "excluded") && expression[i + 1].Text == ".")
            { result.Add(Raw("VALUES(" + Quote(Name(expression[i + 2])) + ")")); i += 2; }
            else result.Add(expression[i]);
        }
        return Render(result);
    }

    private static int FindSequence(List<Token> tokens, params string[] names)
    {
        for (var i = 0; i <= tokens.Count - names.Length; i++)
            if (names.Select((name, offset) => Is(tokens[i + offset], name)).All(match => match)) return i;
        return -1;
    }
    private static int FindTop(List<Token> tokens, string first, string? second = null, int start = 0)
    {
        var depth = 0;
        for (var i = start; i < tokens.Count; i++)
        {
            if (tokens[i].Text == "(") { depth++; continue; }
            if (tokens[i].Text == ")") { depth--; continue; }
            if (depth == 0 && Is(tokens[i], first) && (second == null || i + 1 < tokens.Count && Is(tokens[i + 1], second))) return i;
        }
        return -1;
    }
    private static int Matching(List<Token> tokens, int opening)
    {
        var depth = 0;
        for (var i = opening; i < tokens.Count; i++)
        { if (tokens[i].Text == "(") depth++; else if (tokens[i].Text == ")" && --depth == 0) return i; }
        throw Unsupported("Unbalanced parentheses");
    }
    private static List<List<Token>> Split(List<Token> tokens, string delimiter)
    {
        List<List<Token>> result = []; List<Token> current = []; var depth = 0;
        foreach (var token in tokens)
        {
            if (token.Text == "(") depth++;
            if (token.Text == ")") depth--;
            if (depth < 0) throw Unsupported("Unbalanced parentheses");
            if (depth == 0 && token.Text == delimiter) { if (current.Count > 0) result.Add(current); current = []; }
            else current.Add(token);
        }
        if (depth != 0) throw Unsupported("Unbalanced parentheses");
        if (current.Count > 0) result.Add(current);
        return result;
    }
    private static List<Token> Tokenize(string sql)
    {
        List<Token> result = [];
        for (var i = 0; i < sql.Length;)
        {
            var ch = sql[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (i + 1 < sql.Length && ch == '-' && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; continue; }
            if (i + 1 < sql.Length && ch == '/' && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw Unsupported("Unterminated comment"); i = end + 2; continue;
            }
            var start = i++;
            if (ch is '\'' or '"' or '`')
            {
                var closed = false;
                while (i < sql.Length)
                {
                    if (sql[i++] != ch) continue;
                    if (i < sql.Length && sql[i] == ch) { i++; continue; }
                    closed = true; break;
                }
                if (!closed) throw Unsupported("Unterminated SQL quote");
                result.Add(new(sql[start..i], Kind.Quoted)); continue;
            }
            if (ch is '$' or '@')
            {
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                if (i == start + 1) throw Unsupported("Invalid parameter");
                result.Add(new(sql[start..i], Kind.Parameter)); continue;
            }
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_')
            {
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                result.Add(new(sql[start..i])); continue;
            }
            if (i < sql.Length && new[] { "<=", ">=", "<>", "!=", "||", ":=" }.Contains(sql.Substring(start, 2), StringComparer.Ordinal)) i++;
            result.Add(new(sql[start..i], Kind.Symbol));
        }
        return result;
    }
    private static bool Starts(List<Token> tokens, params string[] names) => tokens.Count >= names.Length && names.Select((name, index) => Is(tokens[index], name)).All(match => match);
    private static bool Is(Token token, string name) => token.Kind != Kind.Parameter && Name(token).Equals(name, StringComparison.OrdinalIgnoreCase);
    private static string Name(Token token) => token.Text.Trim('`');
    private static string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
    private static Token Raw(string sql) => new(sql, Kind.Symbol);
    private static string Render(IEnumerable<Token> tokens)
    {
        var values = tokens.ToArray(); var text = new System.Text.StringBuilder();
        for (var i = 0; i < values.Length; i++)
        {
            // MySQL's native functions (notably COUNT) require the opening parenthesis
            // immediately after their name unless the session enables IGNORE_SPACE.
            if (i > 0 && !(values[i].Text == "(" && values[i - 1].Kind == Kind.Word)) text.Append(' ');
            text.Append(values[i].Text);
        }
        return text.ToString();
    }
    private static string Compact(IEnumerable<Token> tokens) => string.Concat(tokens.Select(token => token.Text));
    private static int First(int fallback, params int[] positions) => positions.Where(position => position >= 0).DefaultIfEmpty(fallback).Min();
    private static NotSupportedException Unsupported(string message) => new("MySQL runtime SQL is outside the reviewed dialect: " + message);
}
