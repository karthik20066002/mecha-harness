using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RJ;
using UnityEngine;
using VoxelWorld;

namespace MechaHarness
{
    internal static class Cfg
    {
        internal static string OutDir = "";
    }

    internal static class Sink
    {
        internal static StreamWriter Events;
        internal static readonly Stopwatch Clock = Stopwatch.StartNew();
        internal static void Init()
        {
            Events = new StreamWriter(Path.Combine(Cfg.OutDir, "events.jsonl"), false, new UTF8Encoding(false));
            Events.AutoFlush = true;
        }
        internal static void Write(string type, object payload)
        {
            try
            {
                if (Events == null) return;
                var row = new SortedDictionary<string, object> { { "t", Math.Round(Clock.Elapsed.TotalSeconds, 3) }, { "type", type }, { "data", payload } };
                Events.WriteLine(JsonConvert.SerializeObject(row));
            }
            catch { }
        }
        internal static void NoteException(string where, Exception e)
        {
            try { HarnessPlugin.Log.LogWarning(where + ": " + e.Message); } catch { }
            Write("exception", new Dictionary<string, object> { { "where", where }, { "error", e.GetType().Name + ": " + e.Message } });
        }
        internal static void Close() { try { if (Events != null) { Events.Flush(); Events.Close(); } } catch { } Events = null; }
    }

    internal sealed class LegalTuple
    {
        internal MechaActController Prefab;
        internal MechaEquipmentController Equipment;
        internal int OptionIndex;
        internal int Direction;
        internal int Tweak;
        internal string Fingerprint;

        internal MechaActOption Option { get { return Prefab.GetOption(OptionIndex); } }
    }

    internal static class Picker
    {
        internal static long UnusableSkipped;
        internal static double EnumerateMsTotal;
        internal static long EnumerateCalls;
        internal static long PickCount;
        internal static long FallbackCount;
        internal static long CanSelectActionCalls;
        internal static long CanSelectOptionCalls;
        internal static long PoolPrefabsTotal;
        internal static long LegalPrefabsTotal;
        internal static long GuaranteedFinds;
        internal static long ExhaustedFinds;

        private static readonly AccessTools.FieldRef<MechaActorController, List<MechaActController>> BreakerCacheRef =
            SafeBreakerCacheRef();

        private static AccessTools.FieldRef<MechaActorController, List<MechaActController>> SafeBreakerCacheRef()
        {
            try { return AccessTools.FieldRefAccess<MechaActorController, List<MechaActController>>("cachedPossibleBreakerActions"); }
            catch { return null; }
        }

        internal static List<MechaActController> SafeBreakerPool(MechaActorController actor)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { return actor.GetPossibleBreakerActions() ?? new List<MechaActController>(); }
                catch (NullReferenceException)
                {
                    try { if (BreakerCacheRef != null) BreakerCacheRef(actor) = null; } catch { }
                    if (attempt == 1) return new List<MechaActController>();
                }
                catch (Exception)
                {
                    return new List<MechaActController>();
                }
            }
            return new List<MechaActController>();
        }

        internal static bool BreakerEligible(MechaActorController actor)
        {
            try
            {
                if (actor.OptedOutOfBreaker) return false;
                if (!actor.HasBreakableActionLock()) return false;
                return SafeBreakerPool(actor).Count > 0;
            }
            catch { return false; }
        }

        internal static bool LegalCombo(MechaActSimulator sim, MechaActController prefab, MechaActOption option,
            GameController gc, int direction, int tweak)
        {
            MechaActSimulationResult ignored;
            return LegalCombo(sim, prefab, option, gc, direction, tweak, out ignored);
        }

        internal static bool LegalCombo(MechaActSimulator sim, MechaActController prefab, MechaActOption option,
            GameController gc, int direction, int tweak, out MechaActSimulationResult simulation)
        {
            CanSelectOptionCalls++;
            ActArgs_Player pa = new ActArgs_Player(gc.ControllerType, direction, tweak);
            MechaActArgs args = sim.MakeArgsFromData(pa.data);
            simulation = sim.Simulate(option, args);
            return sim.CanSelectOption(option, args, simulation);
        }

        internal static string FingerprintOf(MechaActController prefab, MechaActOption option, MechaActSimulationResult result)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(prefab.AssetId).Append('|').Append(option.GetType().Name).Append('|')
                    .Append(result.effectiveFrame).Append('|').Append(result.priority).Append('|')
                    .Append(result.displayOnly ? "1" : "0");
                foreach (SimCell cell in result.cells.OrderBy(c => c.pos.x).ThenBy(c => c.pos.y).ThenBy(c => c.pos.z))
                {
                    sb.Append('|').Append(cell.pos.x).Append(',').Append(cell.pos.y).Append(',').Append(cell.pos.z)
                        .Append(':').Append(cell.style).Append(':').Append(cell.direction)
                        .Append(':').Append(cell.noClick ? "1" : "0")
                        .Append(':').Append(cell.hideUntilHovered ? "1" : "0")
                        .Append(':').Append(string.Join("+", (cell.tags ?? new string[0]).OrderBy(x => x, StringComparer.Ordinal).ToArray()));
                }
                if (result.info != null)
                {
                    foreach (string k in result.info.Keys.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        DataDictValue dv;
                        if (result.info.data.TryGetValue(k, out dv))
                            sb.Append('|').Append(k).Append('=').Append(StateCapture.FlattenValue(dv.value, 0));
                    }
                }
                return sb.ToString();
            }
            catch { return null; }
        }

        internal sealed class EnumCtx
        {
            internal ActionActorState ActorState;
            internal ActionGameWorldState WorldState;
            internal List<KeyValuePair<MechaEquipmentController, MechaActController>> Pool;
        }

        internal static EnumCtx PrepareEnumerate(
            MechaActorController actor, GameController gc, bool breakerPoolOnly, List<MechaActController> breakerPool)
        {
            Hero hero = actor.GetComponent<Hero>();
            if (hero == null || hero.equipment == null) return null;
            MatchController mc = gc.matchController;
            if (mc == null) return null;
            ActionGameWorldState worldState = mc.GetSharedWorldState();
            ActionActorState actorState = worldState.GetActorState(actor.actorId);
            if (actorState == null) return null;
            List<KeyValuePair<MechaEquipmentController, MechaActController>> pool =
                new List<KeyValuePair<MechaEquipmentController, MechaActController>>();
            HashSet<MechaActController> seen = new HashSet<MechaActController>();
            if (breakerPoolOnly && breakerPool != null)
            {
                foreach (MechaActController prefab in breakerPool)
                {
                    if (prefab == null || !seen.Add(prefab)) continue;
                    pool.Add(new KeyValuePair<MechaEquipmentController, MechaActController>(
                        hero.equipment.GetEquipmentForAction(prefab), prefab));
                }
            }
            else
            {
                foreach (MechaEquipmentController eq in hero.equipment.GetAllEquipments())
                {
                    if (eq == null) continue;
                    foreach (MechaActController prefab in eq.actions)
                    {
                        if (prefab == null || !seen.Add(prefab)) continue;
                        if (eq.IsActionDisabled(prefab)) continue;
                        pool.Add(new KeyValuePair<MechaEquipmentController, MechaActController>(eq, prefab));
                    }
                }
            }
            return new EnumCtx { ActorState = actorState, WorldState = worldState, Pool = pool };
        }

        internal static IEnumerable<int> EnumerateSteps(EnumCtx ctx, GameController gc, List<LegalTuple> tuples, int sliceMs)
        {
            Stopwatch slice = Stopwatch.StartNew();
            foreach (KeyValuePair<MechaEquipmentController, MechaActController> entry in ctx.Pool)
            {
                MechaActController prefab = entry.Value;
                MechaActSimulator sim = MechaActSimulator.CreateSimulator(prefab, gc.ControllerType, ctx.ActorState, ctx.WorldState);
                bool usable = false;
                try { usable = MechaActSimulator.CanSelectGeneral(sim, ctx.ActorState); } catch { usable = false; }
                if (!usable) { UnusableSkipped++; continue; }
                int totalOptions = prefab.GetTotalOptions();
                int tweakMax = 0;
                try { if (prefab.tweaker != null) tweakMax = prefab.tweaker.max; } catch { tweakMax = 0; }
                for (int oi = 0; oi < totalOptions; oi++)
                {
                    MechaActOption option = prefab.GetOption(oi);
                    foreach (int rotation in option.GetRotations())
                    {
                        int direction = GridMovement.RotateDirection(rotation, ctx.ActorState.direction);
                        for (int tweak = 0; ; tweak += 10)
                        {
                            MechaActSimulationResult simResult;
                            if (LegalCombo(sim, prefab, option, gc, direction, tweak, out simResult))
                            {
                                tuples.Add(new LegalTuple
                                {
                                    Prefab = prefab,
                                    Equipment = entry.Key,
                                    OptionIndex = oi,
                                    Direction = direction,
                                    Tweak = tweak,
                                    Fingerprint = FingerprintOf(prefab, option, simResult)
                                });
                            }
                            if (sliceMs > 0 && slice.ElapsedMilliseconds >= sliceMs)
                            {
                                yield return tuples.Count;
                                slice.Reset();
                                slice.Start();
                            }
                            if (tweak >= tweakMax) break;
                        }
                    }
                }
            }
        }

        internal static List<LegalTuple> Enumerate(
            MechaActorController actor, GameController gc, bool breakerPoolOnly, List<MechaActController> breakerPool)
        {
            Stopwatch sw = Stopwatch.StartNew();
            List<LegalTuple> tuples = new List<LegalTuple>();
            try
            {
                EnumCtx ctx = PrepareEnumerate(actor, gc, breakerPoolOnly, breakerPool);
                if (ctx != null) foreach (int _ in EnumerateSteps(ctx, gc, tuples, 0)) { }
            }
            catch (Exception e)
            {
                Sink.NoteException("Enumerate", e);
            }
            finally
            {
                EnumerateMsTotal += sw.Elapsed.TotalMilliseconds;
                EnumerateCalls++;
            }
            return tuples;
        }

        internal static LegalTuple PickRandom(List<LegalTuple> tuples, int seedBase, int actorId, int step)
        {
            if (tuples == null || tuples.Count == 0) return null;
            int seed = unchecked((int)((seedBase * 2654435761L) ^ (actorId * 40503L) ^ (step * 97L)));
            System.Random rng = new System.Random(seed);
            return tuples[rng.Next(tuples.Count)];
        }

        internal static LegalTuple PickWait(List<LegalTuple> tuples)
        {
            if (tuples == null) return null;
            foreach (LegalTuple t in tuples) if (t.Prefab is Act_Wait) return t;
            return null;
        }

        internal static LegalTuple PickTuple(
            MechaActorController actor, GameController gc, int seedBase, int step, bool forceWait, out bool breakerEligible)
        {
            breakerEligible = BreakerEligible(actor);
            if (forceWait)
            {
                LegalTuple wt = WaitTuple(actor, gc);
                if (wt != null) return wt;
            }
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                Hero hero = actor.GetComponent<Hero>();
                if (hero == null || hero.equipment == null) return null;
                MatchController mc = gc.matchController;
                if (mc == null) return null;
                ActionGameWorldState worldState = mc.GetSharedWorldState();
                ActionActorState actorState = worldState.GetActorState(actor.actorId);
                if (actorState == null) return null;
                List<KeyValuePair<MechaEquipmentController, MechaActController>> pool =
                    new List<KeyValuePair<MechaEquipmentController, MechaActController>>();
                List<KeyValuePair<MechaEquipmentController, MechaActController>> candidates =
                    new List<KeyValuePair<MechaEquipmentController, MechaActController>>();
                HashSet<MechaActController> seen = new HashSet<MechaActController>();
                if (breakerEligible)
                {
                    foreach (MechaActController prefab in SafeBreakerPool(actor))
                    {
                        if (prefab == null || !seen.Add(prefab)) continue;
                        pool.Add(new KeyValuePair<MechaEquipmentController, MechaActController>(
                            hero.equipment.GetEquipmentForAction(prefab), prefab));
                    }
                }
                else
                {
                    foreach (MechaEquipmentController eq in hero.equipment.GetAllEquipments())
                    {
                        if (eq == null) continue;
                        foreach (MechaActController prefab in eq.actions)
                        {
                            if (prefab == null || !seen.Add(prefab)) continue;
                            if (eq.IsActionDisabled(prefab)) continue;
                            pool.Add(new KeyValuePair<MechaEquipmentController, MechaActController>(eq, prefab));
                        }
                    }
                }
                PoolPrefabsTotal += pool.Count;
                foreach (KeyValuePair<MechaEquipmentController, MechaActController> entry in pool)
                {
                    CanSelectActionCalls++;
                    if (MechaActSimulator.CanSelectAction(entry.Value, gc, actorState, worldState))
                        candidates.Add(entry);
                }
                LegalPrefabsTotal += candidates.Count;
                if (candidates.Count == 0) return null;
                int seed = unchecked((int)((seedBase * 2654435761L) ^ (actor.actorId * 40503L) ^ (step * 97L)));
                System.Random rng = new System.Random(seed);
                for (int i = candidates.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    KeyValuePair<MechaEquipmentController, MechaActController> tmp = candidates[i];
                    candidates[i] = candidates[j];
                    candidates[j] = tmp;
                }
                HashSet<string> tried = new HashSet<string>();
                foreach (KeyValuePair<MechaEquipmentController, MechaActController> entry in candidates)
                {
                    MechaActController prefab = entry.Value;
                    MechaActSimulator sim = MechaActSimulator.CreateSimulator(prefab, gc.ControllerType, actorState, worldState);
                    int tweakMax = 0;
                    try { if (prefab.tweaker != null) tweakMax = prefab.tweaker.max; } catch { tweakMax = 0; }
                    List<int[]> combos = new List<int[]>();
                    for (int oi = 0; oi < prefab.GetTotalOptions(); oi++)
                    {
                        foreach (int rotation in prefab.GetOption(oi).GetRotations())
                        {
                            int direction = GridMovement.RotateDirection(rotation, actorState.direction);
                            for (int tweak = 0; ; tweak += 10)
                            {
                                combos.Add(new[] { oi, direction, tweak });
                                if (tweak >= tweakMax) break;
                            }
                        }
                    }
                    for (int i = combos.Count - 1; i > 0; i--)
                    {
                        int j = rng.Next(i + 1);
                        int[] tmp = combos[i];
                        combos[i] = combos[j];
                        combos[j] = tmp;
                    }
                    foreach (int[] combo in combos)
                    {
                        string key = combo[0] + "|" + combo[1] + "|" + combo[2];
                        if (!tried.Add(prefab.AssetId + "|" + key)) continue;
                        if (LegalCombo(sim, prefab, prefab.GetOption(combo[0]), gc, combo[1], combo[2]))
                        {
                            GuaranteedFinds++;
                            return new LegalTuple
                            {
                                Prefab = prefab,
                                Equipment = entry.Key,
                                OptionIndex = combo[0],
                                Direction = combo[1],
                                Tweak = combo[2]
                            };
                        }
                    }
                }
                ExhaustedFinds++;
                return null;
            }
            finally
            {
                EnumerateMsTotal += sw.Elapsed.TotalMilliseconds;
                EnumerateCalls++;
            }
        }

        internal static LegalTuple WaitTuple(MechaActorController actor, GameController gc)
        {
            try
            {
                MechaActController prefab = Game.Assets.GetPrefab<MechaActController>("Act_Wait");
                if (prefab == null) return null;
                return new LegalTuple { Prefab = prefab, OptionIndex = 0, Direction = 0, Tweak = 0 };
            }
            catch { return null; }
        }
    }

    internal sealed class ActorSnap
    {
        internal int Id;
        internal readonly SortedDictionary<string, string> Fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    internal sealed class Capture
    {
        internal int Step;
        internal readonly SortedDictionary<int, ActorSnap> Actors = new SortedDictionary<int, ActorSnap>();
        internal readonly SortedDictionary<string, string> Meta = new SortedDictionary<string, string>(StringComparer.Ordinal);
        internal Dictionary<string, byte[]> Terrain = new Dictionary<string, byte[]>();
        internal readonly SortedDictionary<string, string> TerrainChunks = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    internal static class StateCapture
    {
        internal static string Fmt(float v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
        internal static string Fmt(Vector3 v) { return Fmt(v.x) + "," + Fmt(v.y) + "," + Fmt(v.z); }

        internal static string FlattenValue(object value, int depth)
        {
            if (value == null || depth > 4) return value == null ? "null" : "?";
            if (value is DataDict)
            {
                DataDict dd = (DataDict)value;
                List<string> parts = new List<string>();
                foreach (string k in dd.Keys.OrderBy(x => x, StringComparer.Ordinal))
                {
                    DataDictValue dv;
                    if (dd.data.TryGetValue(k, out dv)) parts.Add(k + "=" + FlattenValue(dv.value, depth + 1));
                }
                return "{" + string.Join(";", parts.ToArray()) + "}";
            }
            if (value is string) return (string)value;
            if (value is IEnumerable<string>) return "[" + string.Join(",", ((IEnumerable<string>)value).ToArray()) + "]";
            if (value is int[]) return "[" + string.Join(",", ((int[])value).Select(v => v.ToString(CultureInfo.InvariantCulture)).ToArray()) + "]";
            if (value is uint[]) return "[" + string.Join(",", ((uint[])value).Select(v => v.ToString(CultureInfo.InvariantCulture)).ToArray()) + "]";
            if (value is IEnumerable)
            {
                List<string> parts = new List<string>();
                foreach (object item in (IEnumerable)value) parts.Add(FlattenValue(item, depth + 1));
                return "[" + string.Join(",", parts.ToArray()) + "]";
            }
            if (value is float) return ((float)value).ToString("0.###", CultureInfo.InvariantCulture);
            if (value is double) return ((double)value).ToString("0.###", CultureInfo.InvariantCulture);
            if (value is bool) return (bool)value ? "true" : "false";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        internal static Dictionary<string, byte[]> CopyTerrain(MatchController mc)
        {
            Dictionary<string, byte[]> copy = new Dictionary<string, byte[]>();
            try
            {
                TerrainState ts = mc.GetTerrainState();
                if (ts == null || ts.terrain == null) return copy;
                foreach (KeyValuePair<Vector3Int, NativeVoxel[]> kv in ts.terrain)
                {
                    if (kv.Value == null) continue;
                    byte[] bytes = new byte[kv.Value.Length];
                    for (int i = 0; i < kv.Value.Length; i++) bytes[i] = kv.Value[i].id;
                    copy[kv.Key.x + "," + kv.Key.y + "," + kv.Key.z] = bytes;
                }
            }
            catch (Exception e) { Sink.NoteException("CopyTerrain", e); }
            return copy;
        }

        internal static string TerrainHash(byte[] bytes)
        {
            ulong h = 1469598103934665603UL;
            int nonzero = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                h ^= bytes[i];
                h *= 1099511628211UL;
                if (bytes[i] != 0) nonzero++;
            }
            return h.ToString("x16") + ":" + nonzero;
        }

        internal static Capture CaptureState(MatchController mc, GameController gc, bool withTerrain = true)
        {
            Capture cap = new Capture();
            try
            {
                cap.Step = mc.GetCurrentStep();
                cap.Meta["step"] = mc.GetCurrentStep().ToString(CultureInfo.InvariantCulture);
                cap.Meta["stepsRemaining"] = mc.GetRemainingStepsThisMatch().ToString(CultureInfo.InvariantCulture);
                try { cap.Meta["winner"] = gc.GetGameMode() != null ? gc.GetGameMode().GetWinner(gc).ToString(CultureInfo.InvariantCulture) : "?"; }
                catch { cap.Meta["winner"] = "?"; }
                List<int> alive = new List<int>();
                try { foreach (Actor a in mc.GetRemainingAlivePlayers()) alive.Add(a.id); } catch { }
                alive.Sort();
                cap.Meta["alive"] = string.Join(",", alive.Select(v => v.ToString(CultureInfo.InvariantCulture)).ToArray());

                if (!withTerrain)
                {
                    cap.Meta["terrainDigest"] = "skipped";
                }
                else
                {
                cap.Terrain = CopyTerrain(mc);
                ulong terrainDigest = 1469598103934665603UL;
                foreach (string key in cap.Terrain.Keys.OrderBy(x => x, StringComparer.Ordinal))
                {
                    string hash = TerrainHash(cap.Terrain[key]);
                    cap.TerrainChunks[key] = hash;
                    foreach (char c in hash) { terrainDigest ^= c; terrainDigest *= 1099511628211UL; }
                }
                cap.Meta["terrainDigest"] = terrainDigest.ToString("x16");
                }

                ActionGameWorldState world = mc.GetWorldState();
                foreach (Actor actor in mc.GetActors().OrderBy(a => a.id))
                {
                    ActorSnap snap = new ActorSnap { Id = actor.id };
                    MechaActorController ctrl = actor.controller;
                    if (ctrl == null) { cap.Actors[actor.id] = snap; continue; }
                    snap.Fields["flagged"] = actor.flaggedForRemoval ? "1" : "0";
                    snap.Fields["asset"] = ctrl.AssetId ?? "";
                    snap.Fields["pos"] = Fmt(ctrl.transform.position);
                    snap.Fields["rotEuler"] = Fmt(ctrl.transform.rotation.eulerAngles);
                    snap.Fields["alive"] = ctrl.IsAlive() ? "1" : "0";
                    snap.Fields["actionOrder"] = actor.actionOrder.ToString(CultureInfo.InvariantCulture);
                    snap.Fields["priority"] = actor.priority.ToString(CultureInfo.InvariantCulture);
                    snap.Fields["effectiveFrame"] = actor.effectiveFrame.ToString(CultureInfo.InvariantCulture);
                    snap.Fields["lifetimeSteps"] = actor.lifetimeSteps.ToString(CultureInfo.InvariantCulture);
                    snap.Fields["lastAction"] = (ctrl.lastActionAssetId ?? "") + "|" + (ctrl.lastActionManual ? "manual" : "auto");
                    ActiveAction active = actor.activeAction;
                    snap.Fields["active"] = active == null ? "" :
                        active.actionController.AssetId + "#" + active.step + "#" + (active.finished ? "fin" : "run") + "#" + (active.fromQueuedAction != null && active.fromQueuedAction.manual ? "manual" : "auto");
                    QueuedAction next = null;
                    try { next = actor.NextAction; } catch { }
                    snap.Fields["next"] = next == null ? "" :
                        next.actionControllerPrefab.AssetId + "#" + next.actionControllerPrefab.Options.IndexOf(next.option) + "#" + (next.manual ? "manual" : "auto") + "#" + FlattenValue(next.args != null ? next.args.data : null, 0);

                    Hero hero = ctrl.GetComponent<Hero>();
                    ContextualData ctx = null;
                    try { ctx = ctrl.GetContextualData(); } catch { }
                    if (hero != null)
                    {
                        snap.Fields["hp"] = hero.GetCurrentHP().ToString(CultureInfo.InvariantCulture);
                        snap.Fields["maxHp"] = hero.GetMaxHP().ToString(CultureInfo.InvariantCulture);
                        snap.Fields["damageTaken"] = hero.GetDamageTaken().ToString(CultureInfo.InvariantCulture);
                        snap.Fields["guts"] = hero.GetGuts().ToString(CultureInfo.InvariantCulture);
                        snap.Fields["team"] = hero.team.ToString(CultureInfo.InvariantCulture);
                        snap.Fields["mech"] = hero.mech != null && hero.mech.data != null ? hero.mech.assetId : (hero.mech != null ? hero.mech.assetId : "");
                        try
                        {
                            List<string> eqIds = hero.equipment.GetAllEquipmentIds();
                            snap.Fields["equipment"] = string.Join(",", eqIds.ToArray());
                        }
                        catch { }
                        if (ctx != null)
                        {
                            try
                            {
                                MechaActController burst = MechaActionUtils.GetActControllerPrefab("default.act_burst");
                                if (burst != null && burst.actionData != null)
                                {
                                    int rem = ActionCharges.GetRemainingCharges(gc, ctx, burst.AssetId, burst.actionData);
                                    int max = ActionCharges.GetMaxCharges(gc, ctx, burst.AssetId, burst.actionData);
                                    snap.Fields["burstCharges"] = rem + "/" + max;
                                }
                            }
                            catch { }
                            try
                            {
                                foreach (string actionId in hero.equipment.GetAllActionIds(true))
                                {
                                    MechaActController prefab = MechaActionUtils.GetActControllerPrefab(actionId);
                                    if (prefab == null || prefab.actionData == null) continue;
                                    int rem = ActionCharges.GetRemainingCharges(gc, ctx, actionId, prefab.actionData);
                                    int max = ActionCharges.GetMaxCharges(gc, ctx, actionId, prefab.actionData);
                                    int up = ActionCharges.GetUpgradeLevel(ctx, actionId);
                                    snap.Fields["charge." + actionId] = rem + "/" + max + ":up" + up;
                                }
                            }
                            catch { }
                        }
                    }
                    if (ctx != null)
                    {
                        snap.Fields["lock.stun"] = MechaActSimulator.HasStunLock(ctx) ? "1" : "0";
                        snap.Fields["lock.unbreakable"] = MechaActSimulator.HasUnbreakableStunLock(ctx) ? "1" : "0";
                        snap.Fields["lock.breakableStun"] = MechaActSimulator.HasBreakableStunLock(ctx) ? "1" : "0";
                        snap.Fields["lock.breakableAction"] = MechaActSimulator.HasBreakableActionLock(ctx) ? "1" : "0";
                        snap.Fields["lock.controlled"] = MechaActSimulator.HasControlledActionLock(ctx) ? "1" : "0";
                        try
                        {
                            DataDict saved = ctx.SaveState();
                            DataDict data = saved.Get<DataDict>("data");
                            if (data != null)
                            {
                                foreach (string k in data.Keys.OrderBy(x => x, StringComparer.Ordinal))
                                {
                                    DataDictValue dv;
                                    if (data.data.TryGetValue(k, out dv)) snap.Fields["attr." + k] = FlattenValue(dv.value, 0);
                                }
                            }
                            DataDict rules = saved.Get<DataDict>("rules");
                            if (rules != null)
                            {
                                foreach (string k in rules.Keys.OrderBy(x => x, StringComparer.Ordinal))
                                {
                                    ContextualDataRule rule = rules.Get<ContextualDataRule>(k);
                                    if (rule != null) snap.Fields["rule." + k] = rule.permanent ? "perm" : rule.expire.ToString(CultureInfo.InvariantCulture);
                                }
                            }
                        }
                        catch (Exception e) { snap.Fields["attrError"] = e.Message; }
                    }
                    cap.Actors[actor.id] = snap;
                }
            }
            catch (Exception e) { Sink.NoteException("CaptureState", e); }
            return cap;
        }

        internal static SortedDictionary<string, object> CaptureToObject(Capture cap)
        {
            var actorObjs = new List<object>();
            foreach (ActorSnap snap in cap.Actors.Values)
            {
                var fields = new SortedDictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in snap.Fields) fields[kv.Key] = kv.Value;
                actorObjs.Add(new SortedDictionary<string, object> { { "id", snap.Id }, { "fields", fields } });
            }
            var meta = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in cap.Meta) meta[kv.Key] = kv.Value;
            var chunks = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in cap.TerrainChunks) chunks[kv.Key] = kv.Value;
            return new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { "step", cap.Step }, { "meta", meta }, { "actors", actorObjs }, { "terrainChunks", chunks }
            };
        }

        internal static List<string> Diff(Capture a, Capture b, int maxLines)
        {
            List<string> lines = new List<string>();
            foreach (string key in a.Meta.Keys.Union(b.Meta.Keys).OrderBy(x => x, StringComparer.Ordinal))
            {
                string av, bv;
                a.Meta.TryGetValue(key, out av); b.Meta.TryGetValue(key, out bv);
                if (av != bv) lines.Add("meta." + key + ": " + (av ?? "<missing>") + " != " + (bv ?? "<missing>"));
            }
            foreach (int id in a.Actors.Keys.Union(b.Actors.Keys).OrderBy(x => x))
            {
                if (!a.Actors.ContainsKey(id)) { lines.Add("actor " + id + ": only in B"); continue; }
                if (!b.Actors.ContainsKey(id)) { lines.Add("actor " + id + ": only in A"); continue; }
                ActorSnap sa = a.Actors[id];
                ActorSnap sb = b.Actors[id];
                foreach (string key in sa.Fields.Keys.Union(sb.Fields.Keys).OrderBy(x => x, StringComparer.Ordinal))
                {
                    string av, bv;
                    sa.Fields.TryGetValue(key, out av); sb.Fields.TryGetValue(key, out bv);
                    if (av != bv) lines.Add("actor " + id + "." + key + ": " + Trunc(av) + " != " + Trunc(bv));
                }
            }
            HashSet<string> chunkKeys = new HashSet<string>(a.Terrain.Keys);
            chunkKeys.UnionWith(b.Terrain.Keys);
            int terrainVoxelDiffs = 0;
            List<string> terrainSamples = new List<string>();
            foreach (string key in chunkKeys.OrderBy(x => x, StringComparer.Ordinal))
            {
                byte[] ba, bb;
                bool hasA = a.Terrain.TryGetValue(key, out ba);
                bool hasB = b.Terrain.TryGetValue(key, out bb);
                if (!hasA || !hasB) { terrainVoxelDiffs += 32768; continue; }
                int n = Math.Min(ba.Length, bb.Length);
                for (int i = 0; i < n; i++)
                {
                    if (ba[i] != bb[i])
                    {
                        terrainVoxelDiffs++;
                        if (terrainSamples.Count < 5) terrainSamples.Add(key + "[" + i + "]:" + ba[i] + "!=" + bb[i]);
                    }
                }
            }
            if (terrainVoxelDiffs > 0)
                lines.Add("terrain.voxelDiffs: " + terrainVoxelDiffs + " samples=" + string.Join(";", terrainSamples.ToArray()));
            if (lines.Count > maxLines)
            {
                lines = lines.Take(maxLines).ToList();
                lines.Add("... truncated, more diffs");
            }
            return lines;
        }

        private static string Trunc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "<empty>";
            return s.Length > 160 ? s.Substring(0, 160) + "..." : s;
        }
    }


    internal static class Observation
    {
        internal static readonly Dictionary<int, Dictionary<int, HashSet<string>>> RevealedByUsage =
            new Dictionary<int, Dictionary<int, HashSet<string>>>();
        internal static readonly Dictionary<int, Dictionary<int, SortedDictionary<string, string>>> ScanCharges =
            new Dictionary<int, Dictionary<int, SortedDictionary<string, string>>>();

        internal static void RecordUsage(MechaActorController actor, MechaActController action)
        {
            try
            {
                Hero hero = actor.GetComponent<Hero>();
                if (hero == null || hero.equipment == null || action == null) return;
                MechaEquipmentController eq = hero.equipment.GetEquipmentForAction(action);
                if (eq == null || eq.equipmentTemplate == null) return;
                List<Equipment> possible = Game.Hangar.GetAllPossibleEquipmentForMech(hero.mech);
                int candidates = 0;
                foreach (Equipment cand in possible)
                {
                    if (cand == null || cand.data == null) continue;
                    string modId = ContentService.SplitAssetId(cand.assetId).modId;
                    foreach (string actName in cand.data.actions.Concat(cand.data.clashActions))
                    {
                        if (ContentService.InsertModIdIfNone(modId, actName) == action.AssetId) { candidates++; break; }
                    }
                }
                if (candidates != 1) return;
                string eqId = eq.equipmentTemplate.assetId;
                MatchController mc = actor.GameController != null ? actor.GameController.matchController : null;
                if (mc == null) return;
                foreach (Actor other in mc.GetMechs())
                {
                    if (other.id == actor.actorId) continue;
                    Dictionary<int, HashSet<string>> byTarget;
                    if (!RevealedByUsage.TryGetValue(other.id, out byTarget))
                    {
                        byTarget = new Dictionary<int, HashSet<string>>();
                        RevealedByUsage[other.id] = byTarget;
                    }
                    HashSet<string> set;
                    if (!byTarget.TryGetValue(actor.actorId, out set))
                    {
                        set = new HashSet<string>();
                        byTarget[actor.actorId] = set;
                    }
                    set.Add(eqId);
                }
            }
            catch (Exception e) { Sink.NoteException("RecordUsage", e); }
        }

        internal static void RecordScan(Hero scanner, Hero target)
        {
            try
            {
                int scannerId = scanner.GetActorId();
                int targetId = target.GetActorId();
                ContextualData ctx = target.GetContextualData();
                GameController gc = target.controller.GameController;
                SortedDictionary<string, string> charges = new SortedDictionary<string, string>(StringComparer.Ordinal);
                List<string> eqIds = new List<string>();
                foreach (MechaEquipmentController eq in target.equipment.GetAllEquipments())
                {
                    if (eq != null && eq.equipmentTemplate != null) eqIds.Add(eq.equipmentTemplate.assetId);
                }
                foreach (string actionId in target.equipment.GetAllActionIds(true))
                {
                    MechaActController prefab = MechaActionUtils.GetActControllerPrefab(actionId);
                    if (prefab == null || prefab.actionData == null) continue;
                    int rem = ActionCharges.GetRemainingCharges(gc, ctx, actionId, prefab.actionData);
                    int max = ActionCharges.GetMaxCharges(gc, ctx, actionId, prefab.actionData);
                    charges[actionId] = rem + "/" + max;
                }
                Dictionary<int, SortedDictionary<string, string>> byTarget;
                if (!ScanCharges.TryGetValue(scannerId, out byTarget))
                {
                    byTarget = new Dictionary<int, SortedDictionary<string, string>>();
                    ScanCharges[scannerId] = byTarget;
                }
                byTarget[targetId] = charges;
                Dictionary<int, HashSet<string>> usageByTarget;
                if (!RevealedByUsage.TryGetValue(scannerId, out usageByTarget))
                {
                    usageByTarget = new Dictionary<int, HashSet<string>>();
                    RevealedByUsage[scannerId] = usageByTarget;
                }
                HashSet<string> set;
                if (!usageByTarget.TryGetValue(targetId, out set))
                {
                    set = new HashSet<string>();
                    usageByTarget[targetId] = set;
                }
                foreach (string eqId in eqIds) set.Add(eqId);
            }
            catch (Exception e) { Sink.NoteException("RecordScan", e); }
        }

        private static bool IsEnemyTo(ActionActorState observer, ActionActorState target)
        {
            if (observer.actorId == target.actorId) return false;
            if (observer.team == -1 || target.team == -1) return true;
            return observer.team != target.team;
        }

        private static MechaActController burstPrefabCache;
        private static bool burstPrefabResolved;

        internal static SortedDictionary<string, object> Build(int observerId, MatchController mc, GameController gc, int mode)
        {
            bool fullInfo = mode >= 2;
            bool loadout = mode >= 1;
            if (!burstPrefabResolved)
            {
                burstPrefabResolved = true;
                try { burstPrefabCache = MechaActionUtils.GetActControllerPrefab("default.act_burst"); } catch { burstPrefabCache = null; }
            }
            ActionGameWorldState world = mc.GetWorldState();
            ActionActorState observerState = world.GetActorState(observerId);
            List<object> actorObjs = new List<object>();
            foreach (ActionActorState ast in world.GetActorStates().OrderBy(a => a.actorId))
            {
                MechaActorController ctrl = mc.GetActorController(ast.actorId);
                Hero hero = ctrl != null ? ctrl.GetComponent<Hero>() : null;
                ContextualData ctx = null;
                try { ctx = ctrl != null ? ctrl.GetContextualData() : null; } catch { }
                bool self = ast.actorId == observerId;
                bool hiddenToObserver = false;
                if (!self && ctx != null && observerState != null)
                {
                    bool hidden = false;
                    try { hidden = ctx.Get("Hidden", false); } catch { }
                    hiddenToObserver = hidden && IsEnemyTo(observerState, ast) &&
                        Vector3.Distance(ast.position, observerState.position) > 1.5f;
                }
                var obj = new SortedDictionary<string, object>(StringComparer.Ordinal);
                obj["id"] = ast.actorId;
                obj["isSelf"] = self;
                obj["team"] = ast.team;
                obj["alive"] = ast.alive;
                obj["mechType"] = ast.mechAssetId;
                obj["hiddenToObserver"] = hiddenToObserver;
                if (hiddenToObserver && !fullInfo)
                {
                    obj["gridPosition"] = null;
                    obj["direction"] = null;
                    obj["hp"] = null;
                    obj["maxHp"] = null;
                }
                else
                {
                    Vector3Int gp = Vector3Int.FloorToInt(ast.position);
                    obj["gridPosition"] = gp.x + "," + gp.y + "," + gp.z;
                    obj["direction"] = ast.direction;
                    obj["hp"] = ast.hp;
                    obj["maxHp"] = ast.maxHp;
                }
                if (hero != null && ctx != null)
                {
                    obj["guts"] = hero.GetGuts();
                    obj["gutsLevel"] = ctx.Get("Guts_Level", 1);
                    if (burstPrefabCache != null && burstPrefabCache.actionData != null)
                    {
                        int burstRem = ActionCharges.GetRemainingCharges(gc, ctx, burstPrefabCache.AssetId, burstPrefabCache.actionData);
                        obj["burstReady"] = (hiddenToObserver && !fullInfo) ? (object)null : (object)(burstRem > 0);
                    }
                    obj["overCapacityMax"] = ast.stateData != null && hero.mech != null &&
                        Game.Hangar.GetPercentOverCapacity(hero.mech, ast.stateData.Get<List<string>>("Equipment") ?? new List<string>()) >= 200;
                    obj["stunLock"] = MechaActSimulator.HasStunLock(ctx);
                    obj["breakableLock"] = MechaActSimulator.HasBreakableActionLock(ctx);
                }
                obj["lastAction"] = ctrl != null ? (ctrl.lastActionAssetId ?? "") : "";
                Actor actorRecord = mc.GetActor(ast.actorId);
                obj["currentAction"] = actorRecord != null && actorRecord.activeAction != null
                    ? actorRecord.activeAction.actionController.AssetId : "";
                List<string> allEq = ast.stateData != null ? ast.stateData.Get<List<string>>("Equipment") : null;
                if (allEq == null) allEq = new List<string>();
                if (self || loadout)
                {
                    obj["equipment"] = allEq.OrderBy(x => x, StringComparer.Ordinal).ToList();
                }
                else
                {
                    List<string> revealed = new List<string>();
                    Dictionary<int, HashSet<string>> byTarget;
                    HashSet<string> set;
                    if (RevealedByUsage.TryGetValue(observerId, out byTarget) &&
                        byTarget.TryGetValue(ast.actorId, out set))
                        revealed = set.OrderBy(x => x, StringComparer.Ordinal).ToList();
                    obj["equipment"] = revealed;
                }
                var charges = new SortedDictionary<string, object>(StringComparer.Ordinal);
                if (hero != null && ctx != null && (self || loadout))
                {
                    foreach (string actionId in hero.equipment.GetAllActionIds(true))
                    {
                        MechaActController prefab = MechaActionUtils.GetActControllerPrefab(actionId);
                        if (prefab == null || prefab.actionData == null) continue;
                        int rem = ActionCharges.GetRemainingCharges(gc, ctx, actionId, prefab.actionData);
                        int max = ActionCharges.GetMaxCharges(gc, ctx, actionId, prefab.actionData);
                        charges[actionId] = rem + "/" + max;
                    }
                }
                else if (!fullInfo && hero != null)
                {
                    Dictionary<int, SortedDictionary<string, string>> byTarget;
                    SortedDictionary<string, string> frozen;
                    if (ScanCharges.TryGetValue(observerId, out byTarget) &&
                        byTarget.TryGetValue(ast.actorId, out frozen))
                    {
                        foreach (KeyValuePair<string, string> kv in frozen) charges[kv.Key] = kv.Value;
                    }
                }
                obj["charges"] = charges;
                if (fullInfo)
                {
                    QueuedAction next = null;
                    try { next = ctrl != null ? ctrl.GetNextAction() : null; } catch { }
                    obj["queuedNextAction"] = next == null ? null :
                        next.actionControllerPrefab.AssetId + "#" + next.actionControllerPrefab.Options.IndexOf(next.option) +
                        "#" + (next.manual ? "manual" : "auto") + "#" + StateCapture.FlattenValue(next.args != null ? next.args.data : null, 0);
                    if (ctx != null)
                    {
                        try { obj["attrs"] = StateCapture.FlattenValue(ctx.SaveState().Get<DataDict>("data"), 0); }
                        catch { obj["attrs"] = ""; }
                    }
                    obj["stateData"] = ast.stateData != null ? StateCapture.FlattenValue(ast.stateData, 0) : "";
                }
                actorObjs.Add(obj);
            }
            return new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { "observer", observerId },
                { "mode", mode },
                { "step", mc.GetCurrentStep() },
                { "stepsRemaining", mc.GetRemainingStepsThisMatch() },
                { "seed", mc.RandomSeed },
                { "actors", actorObjs }
            };
        }
    }

}
