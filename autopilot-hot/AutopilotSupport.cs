// Staying alive: a healer companion, calling helpers, and getting back up after a death.
using System;
using System.Collections.Generic;
using System.Linq;
using DOL.GS.Commands;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        private long _nextHealerCheck;
        private long _healerMissingSince;
        private long _diedAt;
        private bool _released;
        private bool _announcedWait;

        // ---- extra helpers when things get hard ----
        private readonly List<long> _trouble = new();
        private long _lastHelperSpawn;
        private long _lastQuestHelperSpawn;

        /// <summary>
        /// For a quest monster that is too strong: grows the group (up to a full group of 8) until it is big enough for
        /// that con - orange 5, red 7, purple 8. Returns true once the group is big enough to take it on.
        /// </summary>
        private bool GroupBigEnoughFor(GameNPC mob)
        {
            int con = _p.GetConLevel(mob);
            int needed = con >= 3 ? 8 : con == 2 ? 5 : 1;
            var members = _p.Group?.GetMembersInTheGroup() ?? new List<GameLiving> { _p };
            int size = Math.Max(1, members.Count);
            int alive = members.Count(m => m.IsAlive);
            if (size >= needed && alive >= Math.Min(needed, size)) return true;
            if (size >= 8) return true; // full group: as good as it gets
            if (_p.InCombat || Environment.TickCount64 - _lastQuestHelperSpawn < 15000) return false;

            var have = new HashSet<string>(members.OfType<GameBot>().Where(b => b.CharacterClass != null)
                .Select(b => ((eCharacterClass)b.CharacterClass.ID).ToString().ToLowerInvariant()));
            string next = ExtraHelpers.FirstOrDefault(c => !have.Contains(c)) ?? "warrior";
            _lastQuestHelperSpawn = Environment.TickCount64;
            Say($"{mob.Name} (level {mob.Level}) is too strong for {size}: calling a {next} ({size + 1} of the {needed} we need).");
            new SpawnTemporaryGroupBotCommandHandler().OnCommand(_p.Client, new[] { "&spawn", next });
            return false;
        }

        /// <summary>Something went badly (death, escape, quest monster too strong).</summary>
        public void NoteTrouble(string what)
        {
            _trouble.Add(Environment.TickCount64);
            LogEvent(_p.Name, "trouble: " + what);
        }

        /// <summary>Adds another helper when recent fights went badly. True if it used this tick.</summary>
        public static int QuestGroupMin = 4;   // /autopilot questgroup <1-8>
        private long _lastQuestHelper;

        /// <summary>While questing (any quest in the journal), keep at least QuestGroupMin in the group (counting him).</summary>
        private static bool IsHealerClass(GameLiving l) =>
            l is GameBot b && b.CharacterClass != null &&
            BotPartyRoles.IsHealingClass((eCharacterClass)b.CharacterClass.ID);

        /// <summary>Makes sure a Healer or Shaman helper is in the group. True if it used this tick.</summary>
        private bool KeepHealer()
        {
            if (HealerClass == "off" || Environment.TickCount64 < _nextHealerCheck) return false;
            if (BotLeads) return false;   // the bot's party brings its own healers
            _nextHealerCheck = Environment.TickCount64 + 5000;

            var members = _p.Group?.GetMembersInTheGroup() ?? new System.Collections.Generic.List<GameLiving>();
            bool haveLiving = members.Any(m => IsHealerClass(m) && m.IsAlive);
            if (haveLiving) { _healerMissingSince = 0; return false; }

            if (_healerMissingSince == 0) _healerMissingSince = Environment.TickCount64;
            // A dead healer gets a chance to be brought back first; an absent one is called at once.
            bool deadOneInGroup = members.Any(m => IsHealerClass(m) && !m.IsAlive);
            if (deadOneInGroup && Environment.TickCount64 - _healerMissingSince < 60000) return false;
            if (_p.InCombat) return false;
            if (_p.Group != null && _p.Group.MemberCount >= _p.Group.MaximumMemberCount)
            {
                Note("Your group is full, so I can't call a healer.");
                return false;
            }

            Say($"Calling a {HealerClass} to keep you alive.");
            new SpawnTemporaryGroupBotCommandHandler().OnCommand(_p.Client, new[] { "&spawn", HealerClass });
            _healerMissingSince = Environment.TickCount64; // wait a minute before trying again
            return true;
        }

        /// <summary>Handles being dead. True while dead (nothing else should run).</summary>
        private bool HandleDeath()
        {
            if (_p.IsAlive)
            {
                if (_diedAt != 0)
                {
                    // Back on our feet: start again from here.
                    _diedAt = 0;
                    _released = false;
                    _announcedWait = false;
                    _anchor = Pos(_p);
                    _anchorRegion = _p.CurrentRegionID;
                    _footPos = Pos(_p);
                    _target = null;
                    _offer = null;
                    _travelDest = null;
                    _settleUntil = Environment.TickCount64 + 3000;
                    Say("Back on my feet. Carrying on.");
                }
                return false;
            }

            if (_diedAt == 0)
            {
                _diedAt = Environment.TickCount64;
                CleanupSteed();
                _travelDest = null;
                Say("You died.");
                NoteTrouble("died"); WavesAfterDeath();
            }
            State = "dead";

            // A resurrection offer (from the healer or anyone else): accept it.
            var offer = _p.TempProperties.GetProperty<DOL.GS.Spells.ResurrectSpellHandler>("RESURRECT_OFFER");
            if (offer != null)
            {
                var accept = typeof(DOL.GS.Spells.ResurrectSpellHandler).GetMethod("ResurrectResponceHandler",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (accept != null)
                {
                    Say("Accepting the resurrection.");
                    accept.Invoke(offer, new object[] { _p, (byte)1 });
                    return true;
                }
            }

            // Give a living healer in the group time to come and resurrect; release only if none can.
            bool healerAlive = (_p.Group?.GetMembersInTheGroup() ?? new System.Collections.Generic.List<GameLiving>())
                .Any(m => IsHealerClass(m) && m.IsAlive);
            long waitMs = healerAlive ? 120000 : 10000;
            if (healerAlive && !_announcedWait) { _announcedWait = true; Say("Waiting for the healer to resurrect me (up to 2 minutes)."); }
            if (!_released && Environment.TickCount64 - _diedAt > waitMs)
            {
                _released = true;
                if (healerAlive) Say("No resurrection came; releasing.");
                AutopilotRaid.SendHome(_p);      // a big raid can't be taken to the bind stone: that crashed the game client (12/25)
                _p.Release(eReleaseType.Normal, false);
            }
            return true;
        }
    }
}
