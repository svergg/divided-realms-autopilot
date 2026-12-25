// Wave mode (owner 2026-12-22: "stay in one spot and just summon mobs to us in waves, increasing their level to yellow con
// once they hit green or blue"). Monsters are made at the player's own level, so every wave cons yellow, appear in a ring
// around the camp and run at the group. The next wave comes when this one is dead and the group is ready. They are never
// saved to the world, don't respawn, and are removed when the mode or the autopilot stops.
// /autopilot waves on|off      /autopilot wave size <1-8> (or auto)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.AI.Brain;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static bool WavesOn = true;
        public static int WaveSizeWanted;          // 0 = by itself

        private readonly List<GameNPC> _wave = new();
        private Vector3? _waveSpot;
        /// <summary>Holding a wave camp: nothing may move the player (owner: "we keep porting this needs to be fixed").</summary>
        private bool Camping => WavesOn && (_waveSpot.HasValue ? _waveRegion == _p.CurrentRegionID : CampableHere());
        private long _campableAt; private bool _campable;
        /// <summary>No camp yet, but this is a fine place for one: stay here for it.</summary>
        private bool CampableHere()
        {
            if (Environment.TickCount64 < _campableAt) return _campable;
            _campableAt = Environment.TickCount64 + 3000;
            return _campable = !_p.IsSwimming && GoodCampHere();
        }
        private long _nextRescue, _groupWaitSince, _nextQuietAt;
        /// <summary>Waves since the start or the last death: the first ones are few and of lower level (owner: "start off slow").</summary>
        private int _ramp;

        private void WavesAfterDeath() { EndWaves(); _waveSpot = null; _ramp = 0; _groupWaitSince = 0; _nextQuietAt = 0; }

        /// <summary>Wild monsters standing around here that matter at this level.</summary>
        private int Crowd() => _p.GetNPCsInRadius(1500).Count(n => n.IsAlive && n.Realm == eRealm.None && n is not GameBot && n.Brain is StandardMobBrain
                                                                    && n.Brain is not IControlledBrain && n.Level > _p.Level - 8 && !_wave.Contains(n));

        /// <summary>An open spot well away from wild monsters and towns, in country where the monsters suit the level.</summary>
        private Vector3? QuietCamp() => QuietCamp(_p.Level, null, 0);
        private Vector3? QuietCamp(int level, List<Vector3> avoid, int apart)
        {
            var nav = PathfindingProvider.Instance;
            var region = _p.CurrentRegion;
            if (region == null || !nav.IsAvailable) return null;
            var npcs = region.Objects.OfType<GameNPC>().Where(n => n != null && n.IsAlive && n is not GameBot && n.Brain is not IControlledBrain && (n.Flags & GameNPC.eFlags.FLYING) == 0).ToList();
            var wild = npcs.Where(n => n.Realm == eRealm.None && n.Brain is StandardMobBrain).ToList();
            var wildAt = wild.Select(n => new Vector2(n.X, n.Y)).ToList();
            var townAt = npcs.Where(n => n.Realm != eRealm.None && n is not GameHealer).Select(n => new Vector2(n.X, n.Y)).ToList();
            var near = wild.Where(n => n.Level <= level + 1 && n.Level >= level - 5).OrderBy(_ => Random.Shared.Next()).Take(30).ToList();
            Vector3? best = null; float bestClear = 1400;
            foreach (var m in near)
                foreach (int r in new[] { 1800, 2600 })
                    for (int k = 0; k < 6; k++)
                    {
                        double a = Math.PI * 2 * (k + Random.Shared.NextDouble()) / 6;
                        var raw = new Vector3((float)(m.X + Math.Cos(a) * r), (float)(m.Y + Math.Sin(a) * r), m.Z);
                        var zone = region.GetZone((int)raw.X, (int)raw.Y);
                        if (zone == null || zone.IsRvR || !nav.HasNavmesh(zone)) continue;
                        var floor = nav.GetClosestPoint(zone, raw, 200, 200, 1000, nav.DefaultFilters);
                        if (!floor.HasValue || (zone.IsDivingEnabled && floor.Value.Z < zone.Waterlevel + 20)) continue;
                        var at = new Vector2(floor.Value.X, floor.Value.Y);
                        if (avoid != null && avoid.Any(v => Vector2.Distance(new Vector2(v.X, v.Y), at) < apart)) continue;
                        if (townAt.Any(t => Vector2.Distance(t, at) < 2700)) continue;
                        float clear = wildAt.Count == 0 ? 5000 : wildAt.Min(w => Vector2.Distance(w, at));
                        if (clear > bestClear) { bestClear = clear; best = floor.Value; }
                    }
            LogEvent(_p.Name, best.HasValue ? $"Quiet spot ({(int)best.Value.X},{(int)best.Value.Y}), nearest monster {(int)bestClear} away." : "No quiet spot found.");
            return best;
        }

        /// <summary>Hurt badly at camp: the tank takes the monsters off the player instead of anyone running away.</summary>
        private void TankSaveMe()
        {
            long now = Environment.TickCount64;
            if (now < _nextRescue) return;
            _nextRescue = now + 5000;
            var tank = GroupTank();
            if (tank == null) return;
            int n = 0;
            foreach (var m in _wave)
                if (m.IsAlive && m.TargetObject == _p && m.Brain is StandardMobBrain b)
                {
                    b.AddToAggroList(tank, Math.Max(500, _p.MaxHealth * 4));
                    n++;
                }
            if (n > 0) { Say($"Health {_p.HealthPercent}%: {tank.Name} takes them off you."); NoteTrouble("low health at camp"); }
        }

        private ushort _waveRegion;
        private long _waveAt, _nextWaveAt, _nextTownNote;
        private int _waveNo, _waveExtra, _troubleAtWave;
        private byte _waveLevel;

        /// <summary>Runs the camp. True while it handles the tick (nothing else should wander off).</summary>
        private bool WaveThink()
        {
            CycleThink();
            if (!WavesOn) { if (_wave.Count > 0) EndWaves(); return false; }
            long now = Environment.TickCount64;
            if (_waveSpot.HasValue && _waveRegion != _p.CurrentRegionID) { EndWaves(); _waveSpot = null; }

            // Pick the camp: right here, unless guards or townsfolk are close.
            if (!_waveSpot.HasValue)
            {
                if (_p.InCombat) return false;
                // The whole group first ("start off slow"), at most 3 minutes.
                if (_groupWaitSince == 0) _groupWaitSince = now;
                if (GroupTarget >= AutopilotCalm.GroupReady && Members.Count(m => m.IsAlive) < AutopilotCalm.GroupReady && now - _groupWaitSince < 180000)
                {
                    State = "waiting for the group before making camp";
                    return true;
                }
                if (now >= _nextQuietAt && (_p.IsSwimming || !GoodCampHere() || Crowd() >= 3))
                {
                    _nextQuietAt = now + 20000;
                    var quiet = QuietCamp();
                    if (quiet.HasValue)
                    {
                        Say("Taking the group to a quiet spot for the camp.");
                        HopTo(quiet.Value);
                        return true;
                    }
                }
                if (_p.IsSwimming || !GoodCampHere())
                {
                    if (now > _nextTownNote) { _nextTownNote = now + 60000; Say(_p.IsSwimming ? "No camping in the water; looking for a dry spot." : "Too close to town for waves; heading out to find a camp first."); }
                    return false;   // the normal hunting takes us out to the monsters
                }
                if (Traveling || _steed != null) Dismount();
                SetCampGroundTarget();
                _waveSpot = Pos(_p); _waveRegion = _p.CurrentRegionID; _nextWaveAt = now + 5000;
                _groupWaitSince = 0;
                Say("Camping here. Waves will come to us, easy ones first.");
            }

            // Back to camp (after a release, say).
            float off = Vector2.Distance(new Vector2(_p.X, _p.Y), new Vector2(_waveSpot.Value.X, _waveSpot.Value.Y));
            if (off > 300 && !_p.InCombat)
            {
                // Walked off a bit: the camp moves here, nobody is teleported. Far away (a release after dying): one trip back.
                if (off < 4000 && GoodCampHere()) { if (!_p.IsMoving && _wave.Count == 0) { _waveSpot = null; } else if (_p.IsMoving) { State = "waiting while you move"; return true; } }
                else if (off >= 4000)
                {
                    State = "going back to camp";
                    if (!_p.IsMoving) HopTo(_waveSpot.Value);
                    return true;
                }
                if (!_waveSpot.HasValue) return true;
            }
            if (_steed != null) { Dismount(); return true; }
            if (_homeArrival && off <= 300) { _homeArrival = false; SetCampGroundTarget(); }
            _anchor = _waveSpot.Value;

            _wave.RemoveAll(m => !m.IsAlive || m.ObjectState != GameObject.eObjectState.Active);
            if (_wave.Count > 0)
            {
                if (now - _waveAt > 180000) { LogEvent(_p.Name, "Wave: took over 3 minutes; clearing it."); EndWaves(); return true; }
                foreach (var m in _wave) if (m.TargetObject == null) Provoke(m);
                _target = _wave.OrderBy(m => _p.GetDistanceTo(m)).First();
                return false;   // the fight code takes it
            }

            if (_nextWaveAt == 0)
            {
                // Just cleared: one more next time if it was easy, one fewer after trouble.
                long took = (now - _waveAt) / 1000;
                if (_trouble.Count > _troubleAtWave) _waveExtra = Math.Max(-2, _waveExtra - 1);
                else if (took < 15) _waveExtra = Math.Min(4, _waveExtra + 1);
                LogEvent(_p.Name, $"Wave {_waveNo} cleared in {took}s.");
                _nextWaveAt = now + 4000;
            }
            State = "camping: next wave soon";
            CheckGear(false);
            if (!_p.InCombat && !_p.IsCasting && LastCastSettled() && KeepShrooms(35)) { State = "planting mushrooms"; return true; }
            if (now < _nextWaveAt || _p.InCombat || _p.IsCasting) return true;
            var hurt = Members.FirstOrDefault(m => !m.IsAlive || m.HealthPercent < 65);
            if ((hurt != null || _p.ManaPercent < 45) && now - _nextWaveAt < 45000)
            {
                State = hurt != null ? "camping: waiting for " + hurt.Name : "camping: getting power back";
                if (!_p.IsSitting && _p.ManaPercent < 45) _p.Sit(true);
                return true;
            }
            // The group first, then the monsters (at most 3 minutes, should helpers not come).
            if (_waveNo == 0 && GroupTarget >= AutopilotCalm.GroupReady && Members.Count(m => m.IsAlive) < AutopilotCalm.GroupReady && now - _nextWaveAt < 180000)
            {
                State = "camping: waiting for the group";
                return true;
            }
            if (_p.IsSitting) _p.Sit(false);
            SpawnWave();
            return true;
        }

        /// <summary>Animist mushrooms kept out at the camp's ground target. /autopilot shrooms <0-10></summary>
        public static int ShroomsWanted = 8;
        public static int GroundTargetDistance = 300;     // /autopilot gt <distance>
        private Point3D _campGt;

        /// <summary>The camp's ground target: that far in front of where the character faced when camp was made.</summary>
        public void SetCampGroundTarget()
        {
            double a = _p.Heading * Math.PI * 2 / 4096.0;
            var want = new Vector3(_p.X - (float)Math.Sin(a) * GroundTargetDistance, _p.Y + (float)Math.Cos(a) * GroundTargetDistance, _p.Z);
            var at = SafeDestination(want) ?? want;
            if (Vector3.Distance(at, want) > 250) at = want;
            _campGt = new Point3D((int)at.X, (int)at.Y, (int)at.Z);
            _p.SetGroundTarget(_campGt.X, _campGt.Y, _campGt.Z);
            _p.GroundTargetInView = true;
            _p.Out.SendChangeGroundTarget(_campGt.X, _campGt.Y, _campGt.Z);
        }

        private int ShroomsAtCamp() => _p.CurrentRegion.GetNPCsInRadius(_campGt, 600).Cast<GameNPC>()
            .Count(n => n.IsAlive && n.Brain is TurretFNFBrain b && b.GetPlayerOwner() == _p);

        /// <summary>Plants one more mushroom at the ground target when there are fewer than wanted. True if it cast.</summary>
        private bool KeepShrooms(int minMana)
        {
            if (!WavesOn || _campGt == null || ShroomsWanted < 1 || _p.CharacterClass?.ID != (int)eCharacterClass.Animist) return false;
            if (_p.IsCasting || _p.ManaPercent < minMana || !Settled || !_p.IsWithinRadius(_campGt, 950)) return false;
            var best = Best(s => (s.SpellType == eSpellType.SummonAnimistFnF || s.SpellType == eSpellType.SummonAnimistFnFCustom) && Attacks(s));
            if (!Ready(best.spell) || ShroomsAtCamp() >= ShroomsWanted) return false;
            if (_p.IsSitting) _p.Sit(false);
            return Plant(best, _campGt);
        }

        private bool GoodCampHere()
        {
            var region = _p.CurrentRegion; var zone = _p.CurrentZone;
            if (region == null || zone == null || region.IsCapitalCity || region.HousingEnabled || region.IsRvR || zone.IsRvR) return false;
            return !_p.GetNPCsInRadius(2500).Any(n => n.IsAlive && n.Realm != eRealm.None && n is not GameBot && n is not GameHealer
                                                      && n.Brain is not IControlledBrain && n is not GameTaxi && n is not GameSummonedPet);
        }

        /// <summary>Wild monsters can keep the group busy for minutes; an overdue wave then comes anyway if everyone is in good shape.</summary>
        private void OverdueWave()
        {
            long now = Environment.TickCount64;
            if (_ramp < 3 || !Camping || !_waveSpot.HasValue || _nextWaveAt == 0 || now - _nextWaveAt < 45000) return;
            _wave.RemoveAll(m => !m.IsAlive || m.ObjectState != GameObject.eObjectState.Active);
            if (_wave.Count > 0 || !_p.IsAlive || _p.HealthPercent < 75 || _p.ManaPercent < 45) return;
            if (Members.Any(m => !m.IsAlive || m.HealthPercent < 60) || GroupTank() == null) return;
            if (Vector2.Distance(new Vector2(_p.X, _p.Y), new Vector2(_waveSpot.Value.X, _waveSpot.Value.Y)) > 300) return;
            SpawnWave();
        }

        private void SpawnWave()
        {
            byte level = (byte)Math.Clamp((int)_p.Level, 1, 50);          // the same level as the player cons yellow
            if (_waveLevel != 0 && level > _waveLevel && _ramp > 3) { Say($"Level {level}! The waves go up to level {level} too."); _waveExtra = 0; }
            _waveLevel = level;
            int size = Fighters;
            int count = WaveSizeWanted > 0 ? WaveSizeWanted : Math.Clamp((size >= 7 ? 4 : size >= 4 ? 3 : size >= 2 ? 2 : 1) + _waveExtra, 1, 8);
            if (_p.InCombat) count = Math.Max(1, count - 1);
            if (_ramp < 4)
            {
                level = (byte)Math.Max(1, level - Math.Max(0, 3 - _ramp));
                count = Math.Min(count, 1 + _ramp);
                _waveExtra = Math.Min(_waveExtra, 0);
            }
            _ramp++;
            var look = PickLook(level);
            if (look == null) { _nextWaveAt = Environment.TickCount64 + 15000; Note("I can't find a kind of monster to summon here."); return; }

            double turn = Random.Shared.NextDouble() * Math.PI * 2;
            for (int i = 0; i < count; i++)
            {
                double a = turn + (Math.PI * 1.2) * i / Math.Max(1, count);
                var want = new Vector3(_waveSpot.Value.X + (float)Math.Cos(a) * 650, _waveSpot.Value.Y + (float)Math.Sin(a) * 650, _waveSpot.Value.Z);
                var at = SafeDestination(want);
                // Only where it can walk to us: about the same height and really close to the ring.
                if (!at.HasValue || Math.Abs(at.Value.Z - _waveSpot.Value.Z) > 250 || Vector3.Distance(at.Value, _waveSpot.Value) > 1100
                    || !RideableRoute(at.Value, _waveSpot.Value, out _)) at = _waveSpot.Value + new Vector3(60 + 30 * i, 60, 0);
                var mob = new GameNPC
                {
                    Name = look.Name, Model = look.Model, Size = look.Size, BodyType = look.BodyType, Race = look.Race,
                    MeleeDamageType = look.MeleeDamageType, Realm = eRealm.None, MaxSpeedBase = 200, RoamingRange = 0,
                    RespawnInterval = -1, LoadedFromScript = true, SaveInDB = false,
                    CurrentRegionID = _p.CurrentRegionID, X = (int)at.Value.X, Y = (int)at.Value.Y, Z = (int)at.Value.Z,
                };
                mob.SetOwnBrain(new StandardMobBrain { AggroLevel = 100, AggroRange = 1000 });
                mob.Level = level;
                mob.TempProperties.SetProperty(AutopilotLeftovers.Mark, true);
                if (!mob.AddToWorld()) continue;
                mob.Health = mob.MaxHealth;
                _wave.Add(mob);
                Provoke(mob);
            }
            _waveAt = Environment.TickCount64;
            _nextWaveAt = _wave.Count > 0 ? 0 : _waveAt + 10000;
            _troubleAtWave = _trouble.Count;
            _waveNo++;
            Say($"Wave {_waveNo}: {_wave.Count} {look.Name}{(_wave.Count == 1 ? "" : "s")}, level {level}.");
        }

        /// <summary>Sends a wave monster at the group: at the tank first.</summary>
        private void Provoke(GameNPC mob)
        {
            if (mob.Brain is not StandardMobBrain brain) return;
            var tank = GroupTank();
            if (tank != null) brain.AddToAggroList(tank, 30);
            brain.AddToAggroList(_p, 1);
        }

        /// <summary>An ordinary monster of this region near that level, to copy the look and name (and so the loot) of.</summary>
        private GameNPC PickLook(int level)
        {
            var kinds = _p.CurrentRegion.Objects.OfType<GameNPC>()
                .Where(n => n != null && n.GetType() == typeof(GameNPC) && n.Realm == eRealm.None && n.IsAlive && n.Flags == 0 && !_wave.Contains(n)
                            && n.Brain is StandardMobBrain && !string.IsNullOrEmpty(n.Name) && char.IsLower(n.Name[0])
                            && string.IsNullOrEmpty(n.EquipmentTemplateID) && GameServer.ServerRules.IsAllowedToAttack(_p, n, true))
                .GroupBy(n => n.Name).Where(g => g.Count() >= 3).Select(g => g.First()).ToList();
            if (kinds.Count == 0) return null;
            int best = kinds.Min(k => Math.Abs(k.Level - level));
            var close = kinds.Where(k => Math.Abs(k.Level - level) <= best + 1).ToList();
            return close[Random.Shared.Next(close.Count)];
        }

        public void EndWaves()
        {
            foreach (var m in _wave) try { if (m.ObjectState == GameObject.eObjectState.Active && m.IsAlive) m.Delete(); } catch { }
            if (_target is GameNPC t && _wave.Contains(t)) _target = null;
            _wave.Clear();
            _nextWaveAt = Environment.TickCount64 + 4000;
        }

        /// <summary>Camp wherever we stand now (the next time it's quiet).</summary>
        public void NewCamp() { EndWaves(); _waveSpot = null; }

        // 2026-12-24: the owner's camp in Hy Brasil, with the healer beside it (/autopilot waves home).
        private const ushort HomeRegion = 181;
        private static readonly Vector3 HomeCamp = new(450465, 419793, 4326);
        private bool _homeArrival;
        public string GoHome()
        {
            if (_p.CurrentRegionID != HomeRegion) return "The home camp is in another region; travel there first.";
            if (_p.InCombat) return "Finish this fight first, then type it again.";
            EndWaves();
            _waveSpot = HomeCamp; _waveRegion = HomeRegion; _nextWaveAt = Environment.TickCount64 + 8000;
            _groupWaitSince = 0; _homeArrival = true;
            if (Vector2.Distance(new Vector2(_p.X, _p.Y), new Vector2(HomeCamp.X, HomeCamp.Y)) > 300) HopTo(HomeCamp);
            return "Going back to the home camp.";
        }
    }
}
