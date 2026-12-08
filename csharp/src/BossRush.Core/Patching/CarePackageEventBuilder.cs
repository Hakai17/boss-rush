// SPDX-License-Identifier: GPL-3.0-only
using System;
using SoulsFormats;

namespace BossRush.Core.Patching;

/// <summary>
/// Builds the Roundtable Hold "care package" EMEVD event body.
///
/// <para>
/// <b>Layout (decompiled equivalent):</b>
/// <code>
/// $Event(11105800, Default, function() {
///     // End only when the guard is ON and the 16 fingerprint flags
///     // match this roll. Any miss falls through to the grant.
///     SkipIf(guard OFF or a fingerprint bit differs) → grant;
///     EndUnconditionally();
/// grant:
///     // Write the fingerprint and the guard BEFORE the gives, then
///     // clear the 20 per-item flags so a previous seed cannot block them.
///     Set fingerprint bits;
///     SetEventFlagID(1049308340, ON);
///     Clear per-item flags 1049308360..1049308379;
///     WaitFixedTimeSeconds(1);
///     DirectlyGivePlayerItem(ItemType.Armor, head[0], 1049308360, 1);
///     ...                                                                // 20 calls in head→chest→arms→legs order
/// });
/// </code>
/// </para>
///
/// <para>
/// <b>Why a global flag, not <c>ThisEventSlot()</c>?</b> The
/// <c>EndIf(ThisEventSlot()) / SetThisEventSlot(ON)</c> idiom would be
/// cleaner (no plateau allocation), but empirically the slot completion
/// state does NOT survive a Boss Rush tier warp — when the player warps
/// from Roundtable to a boss arena, m11_10 unloads, and the event slot
/// state goes with it. The vanilla Default+ThisEventSlot pattern (m10_00
/// event 10000519 "Elevator initial flag setting") only persists in
/// contexts where the host map never fully unloads. For our case the
/// warp cycle clears the slot, so we use a flag from the global event-
/// flag table which is map-independent.
/// </para>
///
/// <para>
/// <b>Why the stamp sits before the gives.</b> A miss on the fingerprint
/// falls straight into the grant, with no wait on the reject path. The
/// fingerprint and the guard are written before the give chain so a crash
/// or save-scum mid-grant does not re-deliver the same roll on next load.
/// </para>
/// </summary>
public static class CarePackageEventBuilder
{
    /// <summary>
    /// Build the care-package event from <paramref name="roll"/>. Returns a
    /// freshly-allocated <see cref="EMEVD.Event"/> with id
    /// <see cref="RoundtableCarePackageConstants.CarePackageEventId"/>; the
    /// caller (the splicer) is responsible for inserting it into the
    /// target EMEVD's <c>Events</c> list and wiring it into the constructor.
    /// </summary>
    public static EMEVD.Event BuildEvent(CarePackageRoll roll)
    {
        ArgumentNullException.ThrowIfNull(roll);

        var giveOrder = roll.InGiveOrder();
        if (giveOrder.Count != RoundtableCarePackageConstants.TotalItems)
        {
            throw new InvalidOperationException(
                $"CarePackageRoll produced {giveOrder.Count} ids in give-order, "
                + $"expected {RoundtableCarePackageConstants.TotalItems}.");
        }

        ushort fingerprint = Fingerprint(roll);

        // RestBehavior=Default. The guard + fingerprint at the top handle
        // cross-load dedup; rest behavior just needs to NOT auto-restart
        // the event mid-flight on save-load.
        var ev = new EMEVD.Event(
            id: RoundtableCarePackageConstants.CarePackageEventId,
            restBehavior: EMEVD.Event.RestBehaviorType.Default);

        var instr = ev.Instructions;

        // (1) Bail only when this exact roll was already delivered.
        //     Each check skips the remaining checks and the End when the
        //     flag is in the wrong state, which lands on the grant.
        var checks = new (uint Flag, byte Expected)[1 + RoundtableCarePackageConstants.FingerprintBitCount];
        checks[0] = (RoundtableCarePackageConstants.OneShotGuardFlag, PatchConstants.FlagStateOn);
        for (int bit = 0; bit < RoundtableCarePackageConstants.FingerprintBitCount; bit++)
        {
            byte expected = (byte)(((fingerprint >> bit) & 1) == 1
                ? PatchConstants.FlagStateOn
                : PatchConstants.FlagStateOff);
            checks[bit + 1] = (RoundtableCarePackageConstants.FingerprintFlag(bit), expected);
        }

        for (int i = 0; i < checks.Length; i++)
        {
            byte opposite = checks[i].Expected == PatchConstants.FlagStateOn
                ? PatchConstants.FlagStateOff
                : PatchConstants.FlagStateOn;
            byte skip = (byte)(checks.Length - i);
            instr.Add(InstructionFactory.SkipIfEventFlag(skip, opposite, checks[i].Flag));
        }

        instr.Add(InstructionFactory.EndUnconditionally());

        // (2) Stamp the fingerprint, then the guard, BEFORE the gives.
        //     A crash mid-grant still counts as delivered for this roll.
        for (int bit = 0; bit < RoundtableCarePackageConstants.FingerprintBitCount; bit++)
        {
            uint flag = RoundtableCarePackageConstants.FingerprintFlag(bit);
            bool on = ((fingerprint >> bit) & 1) == 1;
            instr.Add(on
                ? InstructionFactory.SetEventFlagOn(flag)
                : InstructionFactory.SetEventFlagOff(flag));
        }

        instr.Add(InstructionFactory.SetEventFlagOn(
            RoundtableCarePackageConstants.OneShotGuardFlag));

        // (3) Clear per-item dedup flags so a previous seed's gives do
        //     not swallow this roll.
        for (int i = 0; i < giveOrder.Count; i++)
        {
            instr.Add(InstructionFactory.SetEventFlagOff(
                RoundtableCarePackageConstants.PerItemFlag(i)));
        }

        // (4) Settle delay so the engine's load chrome is out of the way
        //     before items pop into the inventory toast.
        instr.Add(InstructionFactory.WaitFixedTimeSeconds(
            RoundtableCarePackageConstants.LoadSettleSeconds));

        // (5) The 20 give calls in stable order: head → chest → arms → legs.
        for (int i = 0; i < giveOrder.Count; i++)
        {
            var (slot, itemId) = giveOrder[i];
            // Slot is information-only here — DirectlyGivePlayerItem takes
            // the EMEVD ItemType byte (Armor=1) regardless of which of
            // the four armor slots the row actually fills.
            _ = slot;

            instr.Add(InstructionFactory.DirectlyGivePlayerItem(
                itemType: PatchConstants.ItemTypeArmor,
                itemId: (uint)itemId,
                eventFlagId: RoundtableCarePackageConstants.PerItemFlag(i),
                count: 1u));
        }

        return ev;
    }

    /// <summary>16-bit FNV-1a of the 20 ids in give order. Two different
    /// rolls can collide; a same-save re-test of a handful of seeds will
    /// not. The event stores one bit per flag.</summary>
    public static ushort Fingerprint(CarePackageRoll roll)
    {
        uint hash = 2166136261u;
        foreach (var (_, id) in roll.InGiveOrder())
        {
            hash ^= (uint)id;
            hash *= 16777619u;
        }
        return (ushort)(hash ^ (hash >> 16));
    }

    /// <summary>Index of the first <c>DirectlyGivePlayerItem</c> in an
    /// event produced by <see cref="BuildEvent"/>.</summary>
    public static int FirstGiveInstructionIndex =>
        (1 + RoundtableCarePackageConstants.FingerprintBitCount) // skip checks
        + 1 // end
        + RoundtableCarePackageConstants.FingerprintBitCount // stamp bits
        + 1 // guard
        + RoundtableCarePackageConstants.TotalItems // clear per-item flags
        + 1; // wait
}
