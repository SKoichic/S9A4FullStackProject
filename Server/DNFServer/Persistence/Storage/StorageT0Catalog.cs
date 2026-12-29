using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace FreshRoot;

internal sealed record MySqlT0TypedLeaf(string Root, string Path, string SourceType);

/// <summary>
/// B0/T0 runtime side of the persistence map. The checked-in catalog is embedded into the
/// assembly; this class exports the FileDb object graph by reflection so the catalog builder
/// cannot silently omit a newly added typed field, and validates the embedded map during dry-run.
/// </summary>
internal static class MySqlT0Catalog
{
	public const string CatalogResourceName = "FreshRoot.T0.persistence-catalog.json";
	public const string GateResourceName = "FreshRoot.G0.source-ledger.json";

	public static IReadOnlyList<MySqlT0TypedLeaf> ExportTypedLeaves()
	{
		Type fileDb = typeof(CharStore).GetNestedType("FileDb", BindingFlags.NonPublic)
			?? throw new InvalidOperationException("CharStore.FileDb was not found.");
		var leaves = new List<MySqlT0TypedLeaf>();
		VisitObject(fileDb, string.Empty, leaves, new HashSet<Type>());
		leaves.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
		return leaves;
	}

	public static async Task<int> ExportTypedAsync(string[] args)
	{
		var document = new JsonObject
		{
			["schemaVersion"] = 1,
			["exporter"] = "FreshRoot.MySqlT0Catalog",
			["typedLeaves"] = new JsonArray(ExportTypedLeaves().Select(leaf => (JsonNode)new JsonObject
			{
				["root"] = leaf.Root,
				["path"] = leaf.Path,
				["type"] = leaf.SourceType
			}).ToArray())
		};
		string json = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
		string output = null;
		for (int index = 0; index < args.Length; index++)
		{
			if (args[index] == "--output" && index + 1 < args.Length)
				output = Path.GetFullPath(args[index + 1]);
		}
		if (output == null)
		{
			Console.Out.WriteLine(json);
		}
		else
		{
			await File.WriteAllTextAsync(output, json + Environment.NewLine, new UTF8Encoding(false)).ConfigureAwait(false);
			Console.WriteLine("[mysql-b0-t0] export PASS leaves=" + leavesCount(document));
		}
		return 0;
	}

	private static int leavesCount(JsonObject document) =>
		document["typedLeaves"] is JsonArray array ? array.Count : 0;

	public static JsonDocument ReadEmbeddedCatalog()
	{
		using Stream stream = typeof(MySqlT0Catalog).Assembly.GetManifestResourceStream(CatalogResourceName)
			?? throw new InvalidOperationException("Embedded T0 catalog is missing: " + CatalogResourceName);
		return JsonDocument.Parse(stream);
	}

	public static JsonDocument ReadEmbeddedGate()
	{
		using Stream stream = typeof(MySqlT0Catalog).Assembly.GetManifestResourceStream(GateResourceName)
			?? throw new InvalidOperationException("Embedded G0 ledger is missing: " + GateResourceName);
		return JsonDocument.Parse(stream);
	}

	public static (int Typed, int Dynamic, int GateEntries) ValidateEmbedded()
	{
		using JsonDocument catalog = ReadEmbeddedCatalog();
		JsonElement root = catalog.RootElement;
		if (root.GetProperty("schemaVersion").GetInt32() != 1)
			throw new InvalidOperationException("Unsupported T0 catalog schema version.");
		JsonElement counts = root.GetProperty("counts");
		int typedCount = 0;
		var typedIds = new HashSet<string>(StringComparer.Ordinal);
		foreach (JsonElement leaf in root.GetProperty("typedLeaves").EnumerateArray())
		{
			typedCount++;
			string id = Required(leaf, "id");
			if (!typedIds.Add(id))
				throw new InvalidOperationException("Duplicate typed T0 leaf id: " + id);
			foreach (string property in new[] { "owner", "batch", "targetTable", "targetField", "mappingClass" })
				Required(leaf, property);
		}
		if (typedCount == 0 || typedCount != counts.GetProperty("typedLeafCount").GetInt32())
			throw new InvalidOperationException("T0 typed leaf count mismatch.");

		int dynamicCount = 0;
		var dynamicIds = new HashSet<string>(StringComparer.Ordinal);
		foreach (JsonElement leaf in root.GetProperty("dynamicKeys").EnumerateArray())
		{
			dynamicCount++;
			string id = Required(leaf, "id");
			if (!dynamicIds.Add(id))
				throw new InvalidOperationException("Duplicate dynamic T0 key id: " + id);
			foreach (string property in new[] { "key", "owner", "batch", "targetTable", "targetField", "mappingClass" })
				Required(leaf, property);
			JsonElement occurrences = leaf.GetProperty("occurrences");
			if (occurrences.ValueKind != JsonValueKind.Array || occurrences.GetArrayLength() == 0)
				throw new InvalidOperationException("Dynamic T0 key has no source occurrence: " + id);
		}
		if (dynamicCount == 0 || dynamicCount != counts.GetProperty("dynamicKeyCount").GetInt32())
			throw new InvalidOperationException("T0 dynamic key count mismatch.");
		if (root.GetProperty("openGaps").GetArrayLength() != 0)
			throw new InvalidOperationException("T0 catalog still has open gaps and cannot pass the B0 gate.");

		using JsonDocument gate = ReadEmbeddedGate();
		JsonElement gateRoot = gate.RootElement;
		if (gateRoot.GetProperty("schemaVersion").GetInt32() != 1)
			throw new InvalidOperationException("Unsupported G0 ledger schema version.");
		JsonElement target = gateRoot.GetProperty("target");
		if (Required(target, "os") != "Windows x64" ||
			Required(target, "mysqlProvisioning") != "external-operator" ||
			Required(target, "mysqlSeries") != "8.4")
			throw new InvalidOperationException("G0 target decision does not match the B0 dry-run contract.");
		int entries = 0;
		foreach (JsonElement entry in gateRoot.GetProperty("entries").EnumerateArray())
		{
			entries++;
			string id = Required(entry, "id");
			if (!entry.GetProperty("allowedForB0").GetBoolean())
				throw new InvalidOperationException("G0 source is not cleared for B0: " + id);
			foreach (string property in new[] { "observedLicense", "allowedUse", "decisionBasis", "releaseGate" })
				Required(entry, property);
		}
		if (entries == 0)
			throw new InvalidOperationException("G0 ledger has no entries.");
		return (typedCount, dynamicCount, entries);
	}

	public static int ValidateCommand()
	{
		try
		{
			(int typed, int dynamicKeys, int gateEntries) = ValidateEmbedded();
			Console.WriteLine("[mysql-b0-t0] catalog PASS typed=" + typed + " dynamicKeys=" + dynamicKeys
				+ " g0Entries=" + gateEntries);
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[mysql-b0-t0] catalog FAIL " + ex.Message);
			return 1;
		}
	}

	private static string Required(JsonElement element, string property)
	{
		if (!element.TryGetProperty(property, out JsonElement value) ||
			value.ValueKind != JsonValueKind.String ||
			string.IsNullOrWhiteSpace(value.GetString()))
			throw new InvalidOperationException("T0/G0 catalog field is missing: " + property);
		return value.GetString();
	}

	private static void VisitObject(Type type, string prefix, List<MySqlT0TypedLeaf> leaves, HashSet<Type> active)
	{
		if (!active.Add(type))
			throw new NotSupportedException("Recursive JSON type is not allowed in FileDb: " + type.FullName);
		foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(candidate => candidate.GetIndexParameters().Length == 0 && candidate.GetMethod != null))
		{
			if (property.Name == "EqualityContract")
				continue;
			JsonIgnoreAttribute ignore = property.GetCustomAttribute<JsonIgnoreAttribute>();
			if (ignore != null && ignore.Condition == JsonIgnoreCondition.Always)
				continue;
			VisitValue(property.PropertyType, Join(prefix, property.Name), leaves, active);
		}
		foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
		{
			if (field.GetCustomAttribute<JsonIncludeAttribute>() == null)
				continue;
			VisitValue(field.FieldType, Join(prefix, field.Name), leaves, active);
		}
		active.Remove(type);
	}

	private static void VisitValue(Type type, string path, List<MySqlT0TypedLeaf> leaves, HashSet<Type> active)
	{
		Type nullable = Nullable.GetUnderlyingType(type);
		if (nullable != null)
			type = nullable;
		if (IsScalar(type))
		{
			string[] parts = path.Split('.');
			leaves.Add(new MySqlT0TypedLeaf(parts[0].Replace("[*]", string.Empty), path, FriendlyType(type)));
			return;
		}
		Type? valueType = DictionaryValueType(type);
		if (valueType != null)
		{
			VisitValue(valueType, path + "[*]", leaves, active);
			return;
		}
		Type? itemType = EnumerableItemType(type);
		if (itemType != null)
		{
			VisitValue(itemType, path + "[*]", leaves, active);
			return;
		}
		if (type.IsClass || (type.IsValueType && !type.IsPrimitive && !type.IsEnum))
		{
			// A recursive record map (for example BladeSongState.AdditionalCharacters)
			// is a finite relational parent/child shape, not an opaque blob. Export the
			// recursion boundary once; the catalog builder gives it a recursive-record-map
			// row so the map cannot silently omit descendants.
			if (active.Contains(type))
			{
				string[] recursiveParts = path.Split('.');
				leaves.Add(new MySqlT0TypedLeaf(recursiveParts[0].Replace("[*]", string.Empty), path, "recursive:" + FriendlyType(type)));
				return;
			}
			VisitObject(type, path, leaves, active);
			return;
		}
		string[] scalarParts = path.Split('.');
		leaves.Add(new MySqlT0TypedLeaf(scalarParts[0].Replace("[*]", string.Empty), path, FriendlyType(type)));
	}

	private static bool IsScalar(Type type)
	{
		if (type.IsEnum || type == typeof(string) || type == typeof(bool) || type == typeof(decimal) ||
			type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
			type == typeof(TimeSpan) || type == typeof(byte[]) || type == typeof(object) ||
			typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) ||
			type == typeof(JsonElement?))
			return true;
		return type.IsPrimitive;
	}

	private static Type? DictionaryValueType(Type type)
	{
		foreach (Type contract in type.GetInterfaces().Concat(new[] { type }))
		{
			if (contract.IsGenericType)
			{
				Type definition = contract.GetGenericTypeDefinition();
				if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
					return contract.GetGenericArguments()[1];
			}
		}
		return null;
	}

	private static Type? EnumerableItemType(Type type)
	{
		if (type == typeof(string) || type == typeof(byte[]))
			return null;
		foreach (Type contract in type.GetInterfaces().Concat(new[] { type }))
		{
			if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>))
				return contract.GetGenericArguments()[0];
			if (contract == typeof(IEnumerable))
				return typeof(object);
		}
		return null;
	}

	private static string Join(string prefix, string name) =>
		string.IsNullOrEmpty(prefix) ? name : prefix + "." + name;

	private static string FriendlyType(Type type)
	{
		Type nullable = Nullable.GetUnderlyingType(type);
		if (nullable != null)
			return FriendlyType(nullable) + "?";
		if (type == typeof(string)) return "string";
		if (type == typeof(bool)) return "bool";
		if (type == typeof(int)) return "int";
		if (type == typeof(long)) return "long";
		if (type == typeof(short)) return "short";
		if (type == typeof(byte)) return "byte";
		if (type == typeof(uint)) return "uint";
		if (type == typeof(ulong)) return "ulong";
		if (type == typeof(decimal)) return "decimal";
		if (type == typeof(double)) return "double";
		if (type == typeof(float)) return "float";
		if (type == typeof(byte[])) return "bytes";
		if (type == typeof(DateTime)) return "datetime";
		if (type == typeof(DateTimeOffset)) return "datetimeoffset";
		if (type == typeof(TimeSpan)) return "timespan";
		if (type == typeof(Guid)) return "guid";
		if (type.IsArray) return FriendlyType(type.GetElementType()!) + "[]";
		if (type.IsGenericType)
			return type.Name.Split('`')[0] + "<" + string.Join(",", type.GetGenericArguments().Select(FriendlyType)) + ">";
		if (type == typeof(JsonElement) || type == typeof(JsonElement?)) return "json";
		if (typeof(JsonNode).IsAssignableFrom(type)) return "dynamic-json";
		return type.Name;
	}
}
