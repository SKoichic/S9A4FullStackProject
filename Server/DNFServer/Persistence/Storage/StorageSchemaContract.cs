using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

// 0001–0009 are append-only CREATE TABLE scripts. Read their restricted declaration
// syntax, not SHOW CREATE TABLE (which includes volatile AUTO_INCREMENT counters).
// Future ALTER migrations must explicitly update the resulting contract.
internal static class MySqlSchemaContract
{
	private sealed record Column(string Type, string Nullable, string Collation, string Default, string Extra);
	private static readonly Regex Tables = new(@"CREATE TABLE IF NOT EXISTS `(?<name>\w+)` \(\n(?<body>.*?)\n\) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=(?<collation>\w+);", RegexOptions.Singleline);
	private static readonly Regex Columns = new(@"^`(\w+)` (\w+(?:\(\d+\))?(?: UNSIGNED)?)(?: CHARACTER SET \w+ COLLATE (\w+))? (NOT )?NULL(?: DEFAULT ('[^']*'|\d+))?( AUTO_INCREMENT)?$");
	private static readonly Regex Keys = new(@"^(PRIMARY KEY|UNIQUE KEY|KEY)(?: `(\w+)`)? \(([^)]+)\)$");
	private static readonly Regex Foreign = new(@"^CONSTRAINT `(\w+)` FOREIGN KEY \(([^)]+)\)\s+REFERENCES `(\w+)` \(([^)]+)\) ON DELETE (\w+)$");
	private static readonly Regex Checks = new(@"^CONSTRAINT `(\w+)` CHECK \(");

	internal static async Task VerifyAsync(MySqlConnection connection, IEnumerable<MySqlMigration> migrations,
		CancellationToken token, string[] required = null)
	{
		var tables = migrations.SelectMany(m => Tables.Matches(m.Sql).Cast<Match>()).ToArray();
		var names = tables.Select(t => t.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
		if (required != null && !names.SetEquals(required))
			throw new MySqlSchemaValidationException("schema_contract_invalid", "Embedded CREATE TABLE declarations differ from the required table list.");
		if (names.Count == 0) return;
		// Only names matched by the identifier pattern in embedded resources enter this list.
		string filter = " WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME IN ('" + string.Join("','", names) + "')";
		var engines = new Dictionary<string, string>();
		var columns = new Dictionary<string, Column>();
		var indexes = new Dictionary<string, string>();
		var foreign = new Dictionary<string, string>();
		var checks = new HashSet<string>();
		async Task Read(string sql, Action<MySqlDataReader> row)
		{
			using var command = new MySqlCommand(sql, connection);
			using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
			while (await reader.ReadAsync(token).ConfigureAwait(false)) row(reader);
		}
		static string Key(MySqlDataReader r) => r.GetString(0) + "." + r.GetString(1);
		await Read("SELECT TABLE_NAME, ENGINE FROM information_schema.TABLES" + filter,
			r => engines.Add(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
		await Read("SELECT TABLE_NAME,COLUMN_NAME,COLUMN_TYPE,IS_NULLABLE,COLLATION_NAME,COLUMN_DEFAULT,EXTRA FROM information_schema.COLUMNS" + filter,
			r => columns.Add(Key(r), new Column(r.GetString(2), r.GetString(3), r.IsDBNull(4) ? "" : r.GetString(4),
				r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6))));
		await Read("SELECT TABLE_NAME,INDEX_NAME,NON_UNIQUE,GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM information_schema.STATISTICS" + filter
			+ " GROUP BY TABLE_NAME,INDEX_NAME,NON_UNIQUE HAVING COUNT(SUB_PART)=0 AND COUNT(COLUMN_NAME)=COUNT(*) AND MIN(IS_VISIBLE)='YES'",
			r => indexes.Add(Key(r), r.GetInt32(2) + ":" + r.GetString(3)));
		await Read("SELECT TABLE_NAME,CONSTRAINT_NAME FROM information_schema.TABLE_CONSTRAINTS" + filter
			+ " AND CONSTRAINT_TYPE='CHECK' AND ENFORCED='YES'", r => checks.Add(Key(r)));
		await Read("SELECT k.TABLE_NAME,k.CONSTRAINT_NAME,REFERENCED_TABLE_NAME,DELETE_RULE,"
			+ "GROUP_CONCAT(k.COLUMN_NAME ORDER BY ORDINAL_POSITION),GROUP_CONCAT(REFERENCED_COLUMN_NAME ORDER BY ORDINAL_POSITION) "
			+ "FROM information_schema.KEY_COLUMN_USAGE k JOIN (SELECT CONSTRAINT_SCHEMA AS TABLE_SCHEMA,TABLE_NAME,CONSTRAINT_NAME,DELETE_RULE "
			+ "FROM information_schema.REFERENTIAL_CONSTRAINTS) f USING(TABLE_SCHEMA,TABLE_NAME,CONSTRAINT_NAME)"
			+ filter.Replace("WHERE TABLE_SCHEMA", "WHERE k.TABLE_SCHEMA").Replace("AND TABLE_NAME", "AND k.TABLE_NAME")
			+ " AND REFERENCED_TABLE_SCHEMA=DATABASE() GROUP BY k.TABLE_NAME,k.CONSTRAINT_NAME,REFERENCED_TABLE_NAME,DELETE_RULE",
			r => foreign.Add(Key(r), string.Join(":", r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5))));

		static string Fields(Group group) => group.Value.Replace("`", "").Replace(" ", "");
		var expectedColumns = names.ToDictionary(n => n, _ => 0);
		var expectedForeign = names.ToDictionary(n => n, _ => 0);
		var expectedChecks = names.ToDictionary(n => n, _ => 0);
		var declaredIndexes = new HashSet<string>(StringComparer.Ordinal);
		foreach (var table in tables)
		{
			string name = table.Groups["name"].Value;
			if (!engines.TryGetValue(name, out var engine)) throw Drift("table_missing", name);
			if (engine != "InnoDB") throw Drift("table_engine_invalid", name);
			foreach (string line in Regex.Split(table.Groups["body"].Value.Trim(), @",\n  (?=\S)"))
			{
				if (Columns.Match(line) is { Success: true, Groups: var c })
				{
					string key = name + "." + c[1].Value;
					string type = c[2].Value.ToLowerInvariant();
					string collation = c[3].Value;
					if (collation == "" && (type.Contains("char") || type.EndsWith("text", StringComparison.Ordinal)))
						collation = table.Groups["collation"].Value;
					var expected = new Column(type, c[4].Success ? "NO" : "YES", collation,
						c[5].Success ? c[5].Value.Trim('\'') : null, c[6].Success ? "auto_increment" : "");
					if (columns.GetValueOrDefault(key) != expected) throw Drift("column_drift", key);
					expectedColumns[name]++;
				}
				else if (Keys.Match(line) is { Success: true, Groups: var i })
				{
					string key = name + "." + (i[2].Success ? i[2].Value : "PRIMARY");
					if (indexes.GetValueOrDefault(key) != (i[1].Value == "KEY" ? "1:" : "0:") + Fields(i[3]))
						throw Drift("index_drift", key);
					declaredIndexes.Add(key);
				}
				else if (Foreign.Match(line) is { Success: true, Groups: var f })
				{
					string key = name + "." + f[1].Value;
					if (foreign.GetValueOrDefault(key) != string.Join(":", f[3].Value, f[5].Value, Fields(f[2]), Fields(f[4])))
						throw Drift("foreign_key_drift", key);
					expectedForeign[name]++;
				}
				else if (Checks.Match(line) is { Success: true, Groups: var check })
				{
					string key = name + "." + check[1].Value;
					if (!checks.Contains(key)) throw Drift("check_missing", key);
					expectedChecks[name]++;
				}
				else throw Drift("schema_contract_invalid", name);
			}
		}
		static int Count<T>(Dictionary<string, T> actual, string table) =>
			actual.Keys.Count(k => k.StartsWith(table + ".", StringComparison.Ordinal));
		static int SetCount(HashSet<string> actual, string table) =>
			actual.Count(k => k.StartsWith(table + ".", StringComparison.Ordinal));
		foreach (string table in names)
		{
			if (Count(columns, table) != expectedColumns[table]) throw Drift("unexpected_column", table);
			// InnoDB may add a non-unique index to support a declared FK.
			// Such an index does not alter uniqueness; an extra unique index does.
			foreach (var index in indexes)
				if (index.Key.StartsWith(table + ".", StringComparison.Ordinal)
					&& !declaredIndexes.Contains(index.Key) && index.Value.StartsWith("0:", StringComparison.Ordinal))
					throw Drift("unexpected_unique_index", index.Key);
			if (Count(foreign, table) != expectedForeign[table]) throw Drift("unexpected_foreign_key", table);
			if (SetCount(checks, table) != expectedChecks[table]) throw Drift("unexpected_check", table);
		}
	}

	private static MySqlSchemaValidationException Drift(string code, string key) =>
		new(code, "MySQL storage schema mismatch: " + code + " (" + key + ").");
}
