using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace AnimalGuard
{
    [DefOf]
    public static class AG_DefOf
    {
        public static TrainableDef AG_AreaGuard;
        public static JobDef AG_GuardAttack;
        public static JobDef AG_GuardRetreat;

        static AG_DefOf() { DefOfHelper.EnsureInitializedInCtor(typeof(AG_DefOf)); }
    }

    public class AGSettings : ModSettings
    {
        public float retreatHealthPct = 0.5f;
        public string retreatAreaName = "피신구역";
        public bool excludePregnant = true;
        public bool excludeJuveniles = true;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref retreatHealthPct, "retreatHealthPct", 0.5f);
            Scribe_Values.Look(ref retreatAreaName, "retreatAreaName", "피신구역");
            Scribe_Values.Look(ref excludePregnant, "excludePregnant", true);
            Scribe_Values.Look(ref excludeJuveniles, "excludeJuveniles", true);
        }
    }

    public class AnimalGuardMod : Mod
    {
        public static AGSettings Settings;

        public AnimalGuardMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<AGSettings>();
        }

        public override string SettingsCategory() => "Animal Area Guard";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            var ls = new Listing_Standard();
            ls.Begin(inRect);
            ls.Label("AG_SettingRetreatHealth".Translate(Settings.retreatHealthPct.ToStringPercent()));
            Settings.retreatHealthPct = Mathf.Round(ls.Slider(Settings.retreatHealthPct, 0.1f, 0.9f) * 20f) / 20f;
            ls.Gap(6f);
            ls.Label("AG_SettingRetreatArea".Translate(), tooltip: "AG_SettingRetreatAreaTip".Translate());
            Settings.retreatAreaName = ls.TextEntry(Settings.retreatAreaName ?? "");
            ls.Gap(6f);
            ls.CheckboxLabeled("AG_SettingExcludePregnant".Translate(), ref Settings.excludePregnant);
            ls.CheckboxLabeled("AG_SettingExcludeJuveniles".Translate(), ref Settings.excludeJuveniles);
            ls.End();
        }
    }

    public static class GuardUtility
    {
        private const float RetreatThreatDistSq = 40f * 40f;

        public static bool IsActiveGuard(Pawn p)
        {
            if (p == null || !p.Spawned || p.Faction != Faction.OfPlayer || !p.RaceProps.Animal) return false;
            if (p.Downed || p.Dead || p.InMentalState) return false;
            if (p.roping != null && p.roping.IsRoped) return false;
            if (p.GetLord() != null) return false;
            if (p.ParentHolder is Pawn_CarryTracker) return false;
            var training = p.training;
            if (training == null || !training.HasLearned(AG_DefOf.AG_AreaGuard) || !training.GetWanted(AG_DefOf.AG_AreaGuard)) return false;
            var s = AnimalGuardMod.Settings;
            if (s.excludePregnant && p.health.hediffSet.HasHediff(HediffDefOf.Pregnant)) return false;
            if (s.excludeJuveniles && (!p.ageTracker.Adult || !p.DevelopmentalStage.Adult())) return false;
            return true;
        }

        public static bool AnyHostilePawn(Map map)
        {
            foreach (IAttackTarget t in map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer))
            {
                if (t.Thing is Pawn p && p.Spawned && !p.Dead && !p.Downed && !p.ThreatDisabled(null)) return true;
            }
            return false;
        }

        public static Area TriggerArea(Pawn pawn)
        {
            Area a = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap;
            return a ?? pawn.Map.areaManager.Home;
        }

        private static bool IsValidThreat(Pawn guard, Pawn t, Area area)
        {
            if (!t.Spawned || t.Dead || t.Downed) return false;
            if (t.Faction == Faction.OfPlayer) return false;
            if (t.IsPrisoner && !PrisonBreakUtility.IsPrisonBreaking(t)) return false;
            if (t.ThreatDisabled(guard) || t.IsPsychologicallyInvisible() || t.Position.Fogged(t.Map)) return false;
            if (!t.HostileTo(guard)) return false;
            if (t.canBeDormant != null && !t.canBeDormant.Awake) return false;
            return area[t.Position];
        }

        public static Job TryMakeJob(Pawn pawn)
        {
            if (!IsActiveGuard(pawn)) return null;
            Map map = pawn.Map;
            Area area = TriggerArea(pawn);
            if (area == null || area.TrueCount == 0) return null;
            var s = AnimalGuardMod.Settings;

            bool hurt = pawn.health.summaryHealth.SummaryHealthPercent < s.retreatHealthPct;
            Pawn nearest = null;
            float best = float.MaxValue;
            foreach (IAttackTarget it in map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer))
            {
                if (!(it.Thing is Pawn t) || !IsValidThreat(pawn, t, area)) continue;
                float d = (t.Position - pawn.Position).LengthHorizontalSquared;
                if (hurt)
                {
                    if (d > RetreatThreatDistSq) continue;
                }
                else if (d >= best || !pawn.CanReach(t, PathEndMode.Touch, Danger.Deadly)) continue;
                if (d < best) { best = d; nearest = t; }
            }
            if (nearest == null) return null;

            if (hurt) return MakeRetreatJob(pawn, nearest);

            Job job = JobMaker.MakeJob(AG_DefOf.AG_GuardAttack, nearest, 120, true);
            job.locomotionUrgency = LocomotionUrgency.Sprint;
            job.killIncappedTarget = false;
            return job;
        }

        private static Job MakeRetreatJob(Pawn pawn, Pawn threat)
        {
            Map map = pawn.Map;
            Area retreat = null;
            string name = AnimalGuardMod.Settings.retreatAreaName;
            if (!string.IsNullOrEmpty(name))
            {
                List<Area> all = map.areaManager.AllAreas;
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].Label == name) { retreat = all[i]; break; }
                }
            }
            if (retreat != null && retreat.TrueCount > 0)
            {
                if (retreat[pawn.Position])
                    return JobMaker.MakeJob(JobDefOf.Wait, 120, true);
                IntVec3 bestCell = IntVec3.Invalid;
                float bestD = float.MaxValue;
                Predicate<IntVec3> valid = c => retreat[c] && c.Standable(map) && pawn.CanReach(c, PathEndMode.OnCell, Danger.Deadly);
                for (int i = 0; i < 3; i++)
                {
                    if (CellFinder.TryFindRandomCellNear(pawn.Position, map, 40, valid, out IntVec3 c, 60))
                    {
                        float d = (c - pawn.Position).LengthHorizontalSquared;
                        if (d < bestD) { bestD = d; bestCell = c; }
                    }
                }
                if (!bestCell.IsValid && CellFinder.TryFindRandomCell(map, valid, out IntVec3 any)) bestCell = any;
                if (bestCell.IsValid)
                {
                    Job go = JobMaker.MakeJob(AG_DefOf.AG_GuardRetreat, bestCell);
                    go.locomotionUrgency = LocomotionUrgency.Sprint;
                    go.expiryInterval = 300;
                    return go;
                }
            }
            return FleeUtility.FleeJob(pawn, threat, 23);
        }
    }

    public class JobGiver_AnimalAreaGuard : ThinkNode_JobGiver
    {
        protected override Job TryGiveJob(Pawn pawn) => GuardUtility.TryMakeJob(pawn);
    }

    public class MapComponent_AnimalGuard : MapComponent
    {
        private static readonly List<Pawn> tmpPawns = new List<Pawn>();

        public MapComponent_AnimalGuard(Map map) : base(map) { }

        public override void MapComponentTick()
        {
            if ((Find.TickManager.TicksGame + map.uniqueID) % 60 != 0) return;
            try
            {
                if (!GuardUtility.AnyHostilePawn(map)) return;
                tmpPawns.Clear();
                tmpPawns.AddRange(map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer));
                for (int i = 0; i < tmpPawns.Count; i++)
                {
                    Pawn p = tmpPawns[i];
                    if (!p.RaceProps.Animal) continue;
                    if (p.InBed()) continue;
                    Job curJob = p.CurJob;
                    JobDef cur = curJob?.def;
                    if (cur != null && !cur.playerInterruptible) { if (cur != AG_DefOf.AG_GuardAttack && cur != JobDefOf.AttackMelee) continue; }
                    if (cur == AG_DefOf.AG_GuardRetreat || cur == JobDefOf.Flee) continue;
                    if (cur == AG_DefOf.AG_GuardAttack || cur == JobDefOf.AttackMelee)
                    {
                        if (p.health.summaryHealth.SummaryHealthPercent >= AnimalGuardMod.Settings.retreatHealthPct) continue;
                    }
                    Job job = GuardUtility.TryMakeJob(p);
                    if (job != null) p.jobs.StartJob(job, JobCondition.InterruptForced, null, resumeCurJobAfterwards: false, cancelBusyStances: false);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce("[AnimalGuard] tick error: " + e, 91827364);
            }
            finally
            {
                tmpPawns.Clear();
            }
        }
    }
}
