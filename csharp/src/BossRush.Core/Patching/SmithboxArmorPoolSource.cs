// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BossRush.Core.Patching;

/// <summary>
/// <see cref="IArmorPoolSource"/> backed by a Smithbox "Stripped Row Names"
/// JSON file for <c>EquipParamProtector</c>. The file ships inside the
/// source mod at
/// <c>.smithbox/Project/Stripped Row Names/EquipParamProtector.json</c> and
/// enumerates every row id in the param table; we use it as the cheapest
/// available "list of every armor id" — no PARAMDEF parsing, no
/// regulation.bin decrypt, no embedded resource.
///
/// <para>
/// <b>Slot inference.</b> Vanilla ER and Shadow of the Erdtree consistently
/// encode the equip slot in the row id's hundreds digit:
/// <c>(id % 1000) / 100</c> ⇒ 0=Head, 1=Chest, 2=Arms, 3=Legs.
/// Empirically (verified against this mod's stripped-names file) ~97%
/// (794 / 820) of EquipParamProtector rows fall into slots 0..3; the
/// remaining ~26 rows in slots 4..9 are cut/test/NPC-only entries which
/// we drop, along with blank titles, "Type N", "Head"/"Body"/"Arms"/"Legs",
/// and hairstyles. Those rows have no ProtectorName text, so the equipment
/// menu draws them as "?ProtectorName?". If the user later supplies a curated
/// allow-list via a different <see cref="IArmorPoolSource"/> implementation,
/// this heuristic becomes irrelevant.
/// </para>
///
/// <para>
/// <b>Determinism.</b> Returned ids are sorted ascending so the seeded
/// picker produces byte-identical output across runs given the same seed
/// + JSON file.
/// </para>
/// </summary>
public sealed class SmithboxArmorPoolSource : IArmorPoolSource
{
    /// <summary>Default relative path inside a source-mod directory.</summary>
    public const string DefaultRelativePath =
        ".smithbox/Project/Stripped Row Names/EquipParamProtector.json";

    /// <summary>
    /// Base-game rows at or above this id are not player armor. The 2M and
    /// 3M bands are NPC / cut entries that <c>DirectlyGivePlayerItem</c>
    /// silently drops. Shadow of the Erdtree player armor lives in
    /// <see cref="DlcPlayerArmorIdFloor"/>..<see cref="DlcPlayerArmorIdCeiling"/>
    /// and is kept even though it sits above this ceiling.
    /// </summary>
    public const int DefaultPlayerObtainableIdCeiling = 2_000_000;

    /// <summary>Inclusive floor of player-obtainable DLC protector ids.</summary>
    public const int DlcPlayerArmorIdFloor = 5_000_000;

    /// <summary>Exclusive ceiling of player-obtainable DLC protector ids.
    /// The single 9M row in the stripped-names file stays out.</summary>
    public const int DlcPlayerArmorIdCeiling = 6_000_000;

    private readonly Dictionary<ArmorSlot, IReadOnlyList<int>> _idsBySlot;

    public SmithboxArmorPoolSource(string jsonPath)
        : this(jsonPath, DefaultPlayerObtainableIdCeiling)
    {
    }

    public SmithboxArmorPoolSource(string jsonPath, int idCeiling)
    {
        if (string.IsNullOrWhiteSpace(jsonPath))
            throw new ArgumentException("jsonPath must be non-empty", nameof(jsonPath));
        if (!File.Exists(jsonPath))
            throw new FileNotFoundException(
                $"Smithbox EquipParamProtector row-names JSON not found at {jsonPath}. "
                + "Expected the source mod to ship the Smithbox project directory; "
                + "if it doesn't, supply a different IArmorPoolSource implementation.",
                jsonPath);

        _idsBySlot = LoadAndBucket(jsonPath, idCeiling);
    }

    /// <inheritdoc/>
    public IReadOnlyList<int> GetIds(ArmorSlot slot)
    {
        return _idsBySlot.TryGetValue(slot, out var list)
            ? list
            : Array.Empty<int>();
    }

    /// <summary>
    /// Convenience: total row count across all four valid slots. Useful
    /// for diagnostic logging from the pipeline runner.
    /// </summary>
    public int TotalIds => _idsBySlot.Values.Sum(l => l.Count);

    // ------------------------------------------------------------------
    private static Dictionary<ArmorSlot, IReadOnlyList<int>> LoadAndBucket(string path, int idCeiling)
    {
        // The Smithbox file shape is:
        //   { "Name": "EquipParamProtector",
        //     "Entries": [ { "ID": <int>, "Entries": [<string>] }, ... ] }
        // We don't care about the names — only the IDs.
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);

        if (!doc.RootElement.TryGetProperty("Entries", out var entriesEl)
            || entriesEl.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                $"Smithbox row-names file at {path} is missing the top-level "
                + "'Entries' array. Is this the right file?");
        }

        // Pre-bucket into HashSets to dedupe (defensive — Smithbox files are
        // unique-per-id by construction but if someone hand-edits we don't
        // want a duplicate id sneaking into the picker pool).
        var buckets = new Dictionary<ArmorSlot, HashSet<int>>
        {
            [ArmorSlot.Head]  = new HashSet<int>(),
            [ArmorSlot.Chest] = new HashSet<int>(),
            [ArmorSlot.Arms]  = new HashSet<int>(),
            [ArmorSlot.Legs]  = new HashSet<int>(),
        };

        foreach (var entry in entriesEl.EnumerateArray())
        {
            if (!entry.TryGetProperty("ID", out var idEl)
                || idEl.ValueKind != JsonValueKind.Number)
                continue;
            if (!idEl.TryGetInt32(out int id)) continue;

            int slotDigit = (id % 1000) / 100;
            // Skip ids whose hundreds digit is 4..9 — cut/test/NPC-only
            // rows that don't correspond to any of the four wearable slots.
            if (slotDigit < 0 || slotDigit > 3) continue;

            // Base game below the ceiling, plus the DLC player-armor window.
            // 2M / 3M / 9M rows are NPC or cut content and stay out.
            bool baseGame = id < idCeiling;
            bool dlc = id >= DlcPlayerArmorIdFloor && id < DlcPlayerArmorIdCeiling;
            if (!baseGame && !dlc) continue;

            // "Type 1", "Travel Hairstyle", and blank Smithbox names are cut
            // or NPC rows. DirectlyGivePlayerItem still accepts the id, and
            // the equipment menu then shows a single "?ProtectorName?" icon
            // because the item-name FMG has no entry for them.
            if (!IsWearablePlayerArmor(ReadRowName(entry))) continue;

            buckets[(ArmorSlot)slotDigit].Add(id);
        }

        // Freeze to sorted IReadOnlyList for the picker's determinism contract.
        var result = new Dictionary<ArmorSlot, IReadOnlyList<int>>(buckets.Count);
        foreach (var kv in buckets)
        {
            var arr = kv.Value.ToArray();
            Array.Sort(arr);
            result[kv.Key] = arr;
        }
        return result;
    }

    private static string? ReadRowName(JsonElement entry)
    {
        if (!entry.TryGetProperty("Entries", out var names)
            || names.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var name in names.EnumerateArray())
        {
            if (name.ValueKind == JsonValueKind.String)
                return name.GetString();
        }
        return null;
    }

    /// <summary>
    /// Smithbox row title is a player armor name. Placeholder rows
    /// ("Type 1", "Head", "Travel Hairstyle") and blank titles are not.
    /// </summary>
    internal static bool IsWearablePlayerArmor(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Equals("Head", StringComparison.Ordinal)
            || name.Equals("Body", StringComparison.Ordinal)
            || name.Equals("Arms", StringComparison.Ordinal)
            || name.Equals("Legs", StringComparison.Ordinal))
            return false;
        if (name.Contains("Hairstyle", StringComparison.OrdinalIgnoreCase))
            return false;
        if (name.StartsWith("Type ", StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(5), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            return false;
        return true;
    }
}
