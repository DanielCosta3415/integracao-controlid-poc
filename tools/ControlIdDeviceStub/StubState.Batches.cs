using System.Text.Json.Nodes;

sealed partial class StubState
{
    public object CreateObjects(JsonNode? body)
    {
        var objectName = body?["object"]?.GetValue<string>() ?? string.Empty;
        var values = body?["values"];
        var ids = new List<long>();
        var array = GetObjectArray(objectName);
        var allocateId = CreateIdAllocator(array, values);

        var initialCount = array.Count;
        try
        {
            foreach (var node in EnumerateNodes(values))
            {
                var clone = (node?.DeepClone() as JsonObject) ?? new JsonObject();
                var id = allocateId(TryGetInt64(clone["id"]));
                clone["id"] = id;
                ids.Add(id);
                array.Add(clone);
            }
        }
        catch
        {
            UndoAppends(array, initialCount);
            throw;
        }

        return new { ids };
    }

    public object CreateOrModifyObjects(JsonNode? body)
    {
        var objectName = body?["object"]?.GetValue<string>() ?? string.Empty;
        var values = body?["values"];
        var array = GetObjectArray(objectName);
        var changes = 0;
        var matchKeys = GetMatchKeys(objectName);
        var initialCount = array.Count;
        var originals = new Dictionary<int, JsonObject>();
        var existingByKey = new Dictionary<string, int>(initialCount, StringComparer.Ordinal);
        for (var index = 0; index < initialCount; index++)
            existingByKey.TryAdd(BuildMatchKey(array[index]!.AsObject(), matchKeys), index);
        // Upserts are sequential: a later row may update a generated ID.
        var allocateId = UsesNumericIdentity(objectName) ? CreateIdAllocator(array, null) : null;

        try
        {
            foreach (var node in EnumerateNodes(values))
            {
                var incoming = (node?.DeepClone() as JsonObject) ?? new JsonObject();
                if (allocateId != null && TryGetInt64(incoming["id"]) is long numericId)
                    incoming["id"] = numericId;
                var matchKey = BuildMatchKey(incoming, matchKeys);
                if (existingByKey.TryGetValue(matchKey, out var index))
                {
                    // Copy each original row once. Rows appended by this batch can simply be dropped.
                    var existing = array[index]!.AsObject();
                    if (index < initialCount && originals.TryAdd(index, existing))
                        array[index] = existing.DeepClone();
                    Merge(array[index]!.AsObject(), incoming);
                    changes++;
                    continue;
                }

                if (allocateId != null)
                {
                    var supplied = TryGetInt64(incoming["id"]);
                    var assigned = allocateId(supplied);
                    if (!supplied.HasValue)
                        incoming["id"] = assigned;
                }

                existingByKey[BuildMatchKey(incoming, matchKeys)] = array.Count;
                array.Add(incoming);
                changes++;
            }
        }
        catch
        {
            UndoAppends(array, initialCount);
            foreach (var (index, original) in originals)
                array[index] = original;
            throw;
        }

        return new { changes };
    }

    private static void UndoAppends(JsonArray array, int initialCount)
    {
        while (array.Count > initialCount)
            array.RemoveAt(array.Count - 1);
    }

    private static IEnumerable<JsonNode?> EnumerateNodes(JsonNode? node)
    {
        return node switch
        {
            JsonArray array => array,
            // A JsonArray would try to take ownership of the request's child node.
            JsonObject obj => new JsonNode?[] { obj },
            _ => Array.Empty<JsonNode?>()
        };
    }

    private static Func<long?, long> CreateIdAllocator(JsonArray array, JsonNode? values)
    {
        static IEnumerable<long> Ids(IEnumerable<JsonNode?> rows) =>
            rows.OfType<JsonObject>().Select(row => TryGetInt64(row["id"])).OfType<long>();

        // Reserve future explicit IDs without changing the order of ordinary batches.
        var reserved = Ids(EnumerateNodes(values)).ToHashSet();
        var cursor = Math.Max(0, Ids(array).DefaultIfEmpty(0).Max());
        return supplied =>
        {
            if (supplied is long id)
            {
                cursor = Math.Max(cursor, id);
                return id;
            }

            do
            {
                if (cursor == long.MaxValue)
                {
                    reserved.UnionWith(Ids(array));
                    cursor = 0;
                }
                cursor++;
            } while (reserved.Contains(cursor));

            return cursor;
        };
    }

    private static string BuildMatchKey(JsonObject item, IReadOnlyList<string> matchKeys)
    {
        if (matchKeys is ["id"] && TryGetInt64(item["id"]) is long id)
            return id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return string.Join('\u001f', matchKeys.Select(key => item[key]?.ToJsonString() ?? string.Empty));
    }

    private static bool UsesNumericIdentity(string objectName)
    {
        return GetMatchKeys(objectName).Contains("id", StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> GetMatchKeys(string objectName)
    {
        return objectName.ToLowerInvariant() switch
        {
            "user_roles" => ["user_id"],
            "user_groups" => ["user_id", "group_id"],
            "actions" => ["group_id"],
            "portal_actions" => ["portal_id", "action_id"],
            "portal_access_rules" => ["portal_id", "access_rule_id"],
            "group_access_rules" => ["group_id", "access_rule_id"],
            "scheduled_unlock_access_rules" => ["scheduled_unlock_id", "access_rule_id"],
            "alarm_zones" => ["zone"],
            "alarm_zone_time_zones" => ["alarm_zone_id", "time_zone_id"],
            "access_rule_time_zones" => ["access_rule_id", "time_zone_id"],
            "contingency_card_access_rules" => ["access_rule_id"],
            "user_access_rules" => ["user_id", "access_rule_id"],
            "area_access_rules" => ["area_id", "access_rule_id"],
            "sec_boxs" => ["id"],
            "custom_thresholds" => ["user_id"],
            "network_interlocking_rules" => ["id"],
            "pins" => ["id"],
            "uhf_tags" => ["id"],
            _ => ["id"]
        };
    }
}
