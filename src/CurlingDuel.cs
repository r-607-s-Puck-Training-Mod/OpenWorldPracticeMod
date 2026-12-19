using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-authoritative curling duel — 1 to 4 players, 4 throws per
    /// player total, split into scored ROUNDS (see "Format selection"
    /// below).  Each round every participant throws their per-round rock
    /// allotment, the house is scored (closest-rock rule), points are
    /// banked, and the sheet is swept clear for the next round.
    ///
    /// Lifecycle mirrors <see cref="SkeeballDuel"/>:
    ///   Start → Running (interleaved throws) → Settling (waiting for
    ///   stones to come to rest) → Ending (results linger) → Idle.
    ///
    /// Per-round mechanics:
    ///   * Each participant's PuckScale + PuckMass are snapshotted then
    ///     forced (1.5× scale, 2.5 mass) so stones look + feel like
    ///     stones; restored on every teardown branch.
    ///   * Each participant's existing /owp_spawn puck is despawned on
    ///     Start and re-spawned on FinalizeDuel.  /owp_spawn is blocked
    ///     for the duration — fresh stones are spawned by the
    ///     controller as each thrower's turn comes up.
    ///   * Stones flagged "released" on first exit from the queue area
    ///     curl while spinning (per-frame lateral bias) and get swept
    ///     by any stick blade in a forward cone (per-frame forward
    ///     boost + side-bias turn, both gated by a per-stone budget).
    ///   * Any stick contact with a released stone past the release-
    ///     grace window marks it Invalid AND despawns it — the player
    ///     loses the throw (no re-spawn), the HUD flashes INVALID.
    ///   * Each thrower has ThrowClockSec to release their stone or
    ///     the throw is auto-forfeited.
    ///
    /// Stones are team-tinted on spawn (Team A blue, Team B red, solo
    /// → blue) and assigned an owner in <see cref="_stoneThrower"/> —
    /// they bypass the standard <see cref="PerPlayerConfigManager"/>
    /// owner registry, so scoring + invalid-touch resolve ownership
    /// through that local map instead.
    ///
    /// Format selection (rocks/round × rounds always = 4 throws each):
    ///   1 player → solo practice, no win/loss.  4 rocks, 1 round.
    ///   2 players → 1v1, single 4-rock end (A B A B A B A B), scored once.
    ///   3 players → FFA, 2 rocks/round × 2 rounds (A B C A B C per round).
    ///   4 players → 2v2, 1 rock/round × 4 rounds (A1 B1 A2 B2 per round).
    ///
    /// In 4p Teams each participant's vanilla hockey team is permanently
    /// reassigned (first two → Blue, last two → Red) so jerseys colour-match
    /// their rocks (not reverted at teardown), and the HUD shows the two
    /// SIDE totals (BLUE / RED) rather than individual names.  Duel rocks
    /// are made distinct blue/red via the curling-internal team without
    /// touching real teams.
    /// </summary>
    public static class CurlingDuel
    {
        // ── Tunables ────────────────────────────────────────────────────
        public const int   MaxPlayers           = 4;
        public const int   ThrowsPerPlayer      = 4;
        public const float ResultsLingerSec     = 5f;
        public const float ForcedPuckScale      = 1.5f;
        private const float HudBroadcastInterval = 0.25f;

        // Scoring + settle
        // Stones whose XZ distance to CurlingHouseCenter is < HouseRadius
        // are inside the house.  Originally derived from the two captured
        // coords (≈3.06m) but in-world the visual ring reads larger;
        // hand-tuned to 3.75m to match the on-screen target.
        public const float HouseRadius          = 3.75f;
        public const float ScoringEpsilon       = 0.05f;
        // Settle thresholds — stone is "treated as at rest" once linear
        // < 0.25 m/s and angular < 0.5 rad/s for SettleHoldSec continuous.
        // IMPORTANT: this is a DETECTION threshold only — we never touch the
        // stone's velocity, so it keeps gliding on natural friction and comes
        // to a real stop on its own.  We just stop WAITING on it sooner so the
        // turn (and end-of-round scoring) advances instead of stalling while a
        // stone micro-creeps to a dead halt.  Raised from 0.1 / 0.2 (per
        // request: "treat them as stopped sooner at 0.25 speed — don't ever
        // freeze or stop them").
        public const float SettleLinearSpeed    = 0.25f;
        public const float SettleAngularSpeed   = 0.5f;
        public const float SettleHoldSec        = 0.5f;
        // Force-settle backstop: if pucks haven't all reached rest
        // within this many seconds of the last release, score anyway.
        public const float MaxSettleSec         = 20f;

        // Released / invalid-touch
        // Time the stone must be moving + outside the queue area before
        // invalid-touch detection arms.  Covers the thrower's own
        // follow-through.
        public const float ReleaseGraceSec      = 0.5f;
        // Per-throw shot clock.  If the active player doesn't release
        // their stone within this many seconds of it being spawned, the
        // throw is auto-forfeited (stone despawned, rotation advances).
        // Without this an afk-at-the-stand player would deadlock the
        // round — TickThrowFlow waits indefinitely for Released = true.
        // Tuned generously so a deliberate player isn't penalised.
        public const float ThrowClockSec        = 60f;

        // Spin curl
        public const float MinPuckSpeedForCurl  = 0.4f;
        public const float MaxSpinForCurl       = 25f;
        // Sign flips one direction <-> the other if playtest shows it
        // reversed.  One-char fix is the whole point.
        public const float SpinCurlDirection    = +1f;
        // Lateral acceleration applied per (spinY * speed) unit.  Tuned
        // permissively on first pass — expect to tweak.
        public const float SpinCurlCoefficient  = 0.012f;

        // Sweep — per-frame friction-reduction proxy.  Real curling
        // brushing reduces ice friction; we approximate by adding a
        // small forward velocity nudge each frame the sweep conditions
        // hold.  Tunable.
        public const float SweepConeRadius      = 1.5f;
        public const float SweepConeAngleDeg    = 40f;
        public const float SweepMinStickSpeed   = 1.5f;
        public const float SweepForwardBoost    = 0.4f;   // m/s² equivalent
        public const float MinPuckSpeedForSweep = 0.1f;
        // Terminal-speed cap for sweep — once a stone is going this
        // fast the boost stops applying so a player can't keep a puck
        // accelerating indefinitely by parking their stick in the
        // cone.  Real curling friction-reduction would self-limit at
        // zero friction; we approximate that ceiling explicitly.
        public const float SweepMaxStoneSpeed   = 8f;
        // Per-stone cumulative sweep budget.  Capped TOTAL seconds of
        // active boost any single stone can receive over its life.
        // Without this, the speed cap above only stops acceleration
        // ABOVE the cap — sweep can still maintain a stone AT the cap
        // indefinitely, producing the "I swept it forever and it just
        // kept going" bug.  Budget bounds the total energy the player
        // can inject so the stone eventually decelerates regardless.
        // Tuned to give meaningful extra reach (~2-3m) without infinite
        // travel.
        public const float SweepBudgetSec       = 3f;
        // Sweep-side turn — sweeping ONE SIDE of the stone (rather than
        // straight in front) nudges the stone laterally toward that
        // side.  Distance from the stone's forward axis at the moment
        // of sweep is normalised to the cone radius, then multiplied
        // by this coefficient.  A stick at the cone edge produces the
        // full lateral push; one in line produces none.  Sign flip
        // const for the same playtest-fix purpose as SpinCurlDirection.
        // Bumped 0.5 → 1.0 (2026-05-29) after a playtest showed
        // typical in-game lateralRatio peaks at ~0.3 (player rarely
        // sweeps right at the cone edge), giving only ~0.45 m total
        // side-drift over a full 3s sweep budget — invisible.  At
        // 1.0 the same 0.3 ratio yields ~0.9 m drift, which reads
        // as a deliberate curl tweak without being arcade-y.
        public const float SweepTurnCoefficient = 1.0f;
        public const float SweepTurnDirection   = +1f;

        // Curling stone physics — heavier mass than the standard puck
        // so collisions transfer more momentum (the "pop" the user
        // wanted) and stones don't get knocked around by stick
        // glancing.  Real stones are ~18 kg; we settle for a value
        // that feels weighty in-game without breaking the existing
        // physics tuning.
        public const float ForcedPuckMass       = 2.5f;

        // HUD flash
        public const float InvalidFlashSec      = 2f;

        // Per-team stone colours.  Team A = blue, Team B = red.  Solo
        // practice defaults to Team A (blue) since there's no opponent
        // to pair against.  The visual signal also serves as the "this
        // stone is a valid curling stone" indicator — invalid stones
        // are despawned mid-round so any colour on the sheet is a
        // scoring candidate.
        public static readonly Color StoneColorTeamA = new Color(0.30f, 0.55f, 1f, 1f);
        public static readonly Color StoneColorTeamB = new Color(1f, 0.30f, 0.30f, 1f);

        // Out-of-area auto-cancel — uses the sheet midpoint as centre
        // (between the thrower stand and the house).
        public const float OutOfAreaDistance    = 25f;
        public const float OutOfAreaGracePeriod = 15f;

        // Lobby-launched spread: one slot per join index (idx 0 → [0],
        // idx 1 → [1], …).  Four "body" coords first (ice-level
        // stands) then four "blade" coords (slightly elevated
        // positions) — all eight are body-teleport destinations.
        // Mirrors DartsDuel.LobbySpots and SkeeballDuel.LobbySpots so
        // every minigame uses the same idx-based spread pattern.
        // With MaxPlayers=4 only the first four are used in practice.
        public static readonly Vector3[] LobbySpots = new[]
        {
            ActivityTeleports.Curling1_Body,
            ActivityTeleports.Curling2_Body,
            ActivityTeleports.Curling3_Body,
            ActivityTeleports.Curling4_Body,
            ActivityTeleports.Curling1_Blade,
            ActivityTeleports.Curling2_Blade,
            ActivityTeleports.Curling3_Blade,
            ActivityTeleports.Curling4_Blade,
        };

        // Centroid of the four "body" lobby spots (slots 0..3) — the
        // ice-level stand area's centre.  Drives:
        //   * Out-of-area auto-cancel (sheet midpoint = (centroid +
        //     house) * 0.5).
        //   * QueueAreaRegistry's 6 m fallback centre + the matching
        //     PuckAttackBehaviour.OpenWorld registration so a thrower
        //     standing on ANY of the eight lobby slots is recognised
        //     as "inside the curling queue".  The legacy A/B midpoint
        //     was 1.7 m off from this centroid, leaving Curling1_Body
        //     at 5.43 m — uncomfortably close to the 6 m boundary.
        public static readonly Vector3 StandCentroid = ComputeStandCentroid();
        private static Vector3 ComputeStandCentroid()
        {
            Vector3 sum = Vector3.zero;
            // Only the four body coords (slots 0..3); blade coords
            // are elevated and would bias the centroid upward.
            for (int i = 0; i < 4; i++) sum += LobbySpots[i];
            return sum / 4f;
        }

        // Between-round pause: stones from the just-finished round linger
        // on the sheet (so players see the result + where rocks landed)
        // before the sheet is swept clear and the next round's first
        // thrower is spawned.  Only used by multi-round formats
        // (FFA = 2 rounds, Teams = 4 rounds); Duel/Solo are single-end.
        public const float RoundBreakSec = 4f;

        // ── State ───────────────────────────────────────────────────────
        private enum GlobalState { Idle, Running, Settling, RoundBreak, Ending }
        private static GlobalState _state = GlobalState.Idle;

        // Round structure.  A "round" is one pass where every participant
        // throws <see cref="_rocksPerRound"/> rocks; the house is then
        // scored, points banked, and (for multi-round formats) the sheet
        // swept clear for the next round.  Derived per-format in Start so
        // total throws always equals <see cref="ThrowsPerPlayer"/>:
        //   Solo / Duel → 4 rocks/round × 1 round  (single traditional end)
        //   FFA         → 2 rocks/round × 2 rounds
        //   Teams       → 1 rock/round  × 4 rounds
        private static int _rocksPerRound = ThrowsPerPlayer;
        private static int _totalRounds   = 1;
        private static int _roundNumber   = 1;   // 1-based; the round in progress
        // HUD-ready one-liner for the round that just finished ("BLUE +2",
        // "Alice +1", "BLANK END") — shown during the RoundBreak linger.
        private static string _lastRoundResultText;

        /// Format of the CURRENT round.  Solo (1) skips win/loss
        /// framing; FFA/Duel/Teams drive different turn rotation +
        /// scoring formulas.
        private enum Format { Solo, FFA, Duel, Teams }
        private static Format _format = Format.Solo;
        // Curling MMR only moves on a full 4-player (2v2) game.
        private static bool _curlingMmrEligible;

        private class Entry
        {
            public ulong  ClientId;
            public string Name;
            public int    Team;              // 0 = A, 1 = B (Teams mode only); else 0
            // Cached thrower stand for this player — one of the
            // eight LobbySpots positions, snapshotted at Start in
            // member-join order (see AssignStands).  Every caller
            // — stone spawn, body teleport, past-tee math — reads
            // the same answer regardless of Dictionary iteration
            // order (undocumented on .NET Framework, and shown to
            // flake under some conditions — 4-player rounds landed
            // all participants at the same stand before this cache
            // existed).
            public Vector3 StandPos;
            public int    ThrowsRemaining;   // total rocks left across the whole game
            // Rocks left in the CURRENT round.  Reset to _rocksPerRound at
            // the start of every round; the round ends once every
            // participant's RoundThrowsRemaining hits 0.  Gates the throw
            // rotation (ThrowsRemaining is now just a redundant total).
            public int    RoundThrowsRemaining;
            public int    LastEndScore;      // points scored in the most recent end
            public int    CumulativeScore;   // sum across ends (currently single-end)
            // 2-second HUD flash window for invalid-touch events on this
            // viewer's slot.  Same pattern as SkeeballDuel.ScoreFlashUntilAbs.
            // Curling's cross-cutting-gate "retry" path is unused — every
            // curling shot's last touch is necessarily inside the curling
            // queue by definition of how stones are spawned, and the
            // released-stone rule subsumes the chase-and-tap exploit.
            public float  InvalidFlashUntilAbs;
            // Separate flash window for a stone that fell off the platform
            // — distinct from InvalidFlashUntilAbs so the HUD shows an
            // "off the sheet" message instead of the (wrong) "touched
            // after release" invalid-touch text.
            public float  FellOffFlashUntilAbs;
        }

        private static readonly Dictionary<ulong, Entry> _players = new Dictionary<ulong, Entry>();
        // Stable insertion-order snapshot taken at Start.  Avoids the
        // Dictionary-enumeration-order gotcha: MSDN doesn't promise
        // insertion order, and in 4-player rounds we observed
        // ResolveStandPos returning the same stand for everyone when
        // called multiple times in quick succession.  Drives both the
        // stand assignment (in AssignStands) and throw rotation
        // (BuildThrowOrder).  Cleared in FinalizeDuel.
        private static readonly List<ulong> _memberOrder = new List<ulong>();
        // Insertion-order rotation — re-derived to mode-specific shape
        // in BuildThrowOrder.  Drives "who's up next".
        private static readonly List<ulong> _throwOrder = new List<ulong>();
        private static int   _throwOrderIdx;
        // All stones spawned by the current round.  Tracked for the
        // end-of-round cleanup despawn.
        private static readonly List<Puck> _roundPucks = new List<Puck>();
        // Per-stone owner map.  Curling stones are spawned directly
        // through PuckManager (not through PerPlayerConfigManager) so
        // the standard owner registry doesn't track them — we have to
        // maintain our own.  Read by scoring and invalid-touch paths
        // to resolve which player threw a given stone, regardless of
        // whether it's the active stone or a previously-released one
        // still sitting on the sheet.
        private static readonly Dictionary<Puck, ulong> _stoneThrower = new Dictionary<Puck, ulong>();
        // Currently in-flight stone (most recently released or about
        // to be).  null between throws.
        private static Puck _activeStone;
        // Time.time when the current active stone was spawned.  Drives
        // the per-throw shot clock: if the player hasn't released
        // within ThrowClockSec the throw is auto-forfeited so an
        // afk-at-the-stand player can't deadlock the round.
        private static float _activeStoneSpawnedAtAbs;
        // Continuous-rest timer per stone for the standard settle check.
        private static readonly Dictionary<Puck, float> _stoneRestStartAbs = new Dictionary<Puck, float>();
        // Last floating-label text sent for each labelled stone.  Lets
        // RefreshStoneLabels resend only when the visible "<thrower> · <dist>m"
        // string actually changes as the stone moves — a settled rock knocked
        // by a later throw re-reads its distance — instead of pushing a
        // network update every frame.  An entry exists iff the stone has
        // received a label (i.e. has settled at least once); kept parallel to
        // the other per-stone maps on every add / remove / clear.
        private static readonly Dictionary<Puck, string> _stoneLabelText = new Dictionary<Puck, string>();

        private static float _settleTimeoutAbs;
        private static float _resultsEndAbs;
        private static float _nextHudBroadcastAbs;
        private static float _outOfAreaCancelAtAbs;
        // Wall-clock at which the round went Running — drives the lobby
        // panel's LIVE-card "elapsed" readout (see TryGetRunningSnapshot).
        private static float _startTimeAbs;
        // Between-attempt feedback — once a stone settles and we
        // advance to the next thrower, we capture a one-line summary
        // of the just-settled stone (thrower name + distance + house
        // status) and surface it in the HUD until the next throw
        // starts.  Cleared on Start / round end so a stale read can't
        // bleed across rounds.
        private static string _lastShotInfo;
        private static float  _lastShotInfoUntilAbs;
        // Wall-clock seconds the between-attempt info stays on the HUD.
        // Shown until the next thrower releases (or this expires).
        private const float LastShotInfoSec = 12f;
        // Set when the active stone gets invalidated mid-flight by the
        // contact-modifier hot path.  Drained on the next Update_Server
        // tick — the throw is consumed even though the stone died, so
        // the active player doesn't get a free re-throw.  Flag-and-
        // drain pattern keeps the contact path side-effect-free w.r.t.
        // state-machine mutation.
        private static bool _advanceQueued;
        // Set alongside _advanceQueued when the queued advance is because
        // the stone FELL OFF the platform (not a post-release touch), so
        // the drain reports the right reason instead of "invalid touch".
        private static bool _advanceFellOff;
        // (Snapshot dicts removed alongside SnapshotAndForceScales —
        // see the comment on the removed method for why.)

        public static bool IsActive => _state != GlobalState.Idle;
        public static bool IsParticipant(ulong clientId) => _players.ContainsKey(clientId);

        /// <summary>
        /// Lobby-panel LIVE-card data for a running curling round.
        /// Returns false when Idle.  Curling has no mode picker, so
        /// <paramref name="mode"/> is always 0.  <paramref name="scoreText"/>
        /// is a short standings line ("Alice 3 · Bob 1"); names are the
        /// participants in stable throw order.
        /// </summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec,
            out System.Collections.Generic.List<string> names, out string scoreText)
        {
            mode = 0; elapsedSec = 0; names = null; scoreText = null;
            if (_state == GlobalState.Idle) return false;
            elapsedSec = _startTimeAbs > 0f ? Mathf.Max(0, Mathf.FloorToInt(Time.time - _startTimeAbs)) : 0;
            names = new System.Collections.Generic.List<string>(_memberOrder.Count);
            var parts = new System.Collections.Generic.List<string>(_memberOrder.Count);
            for (int i = 0; i < _memberOrder.Count; i++)
            {
                if (!_players.TryGetValue(_memberOrder[i], out var e)) continue;
                names.Add(e.Name);
                // CumulativeScore already includes every banked round (EndRound
                // adds LastEndScore into it); LastEndScore lingers as the last
                // round's delta until the next round zeroes it, so adding it
                // here would double-count the most recent round during the
                // RoundBreak / final Ending windows.
                parts.Add(e.Name + " " + e.CumulativeScore);
            }
            scoreText = string.Join(" · ", parts);
            return true;
        }

        /// <summary>
        /// Turn-immunity collector: add the active thrower so their body +
        /// stone become untouchable by everyone else during their turn.
        /// Only while Running (no active thrower during Settling/Ending).
        /// </summary>
        public static void CollectProtectedThrowers(System.Collections.Generic.HashSet<ulong> set)
        {
            if (set == null || _state != GlobalState.Running) return;
            if (_throwOrder.Count == 0) return;
            set.Add(_throwOrder[_throwOrderIdx]);
        }

        /// <summary>
        /// The current thrower's active stone IF <paramref name="clientId"/>
        /// is that thrower — used by <see cref="TurnImmunity"/> to protect
        /// the stone, since curling stones bypass the per-player puck
        /// registry (so TryGetPuck can't find them).  Null otherwise.
        /// </summary>
        public static Puck GetActiveStoneIfThrower(ulong clientId)
        {
            if (_state != GlobalState.Running || _throwOrder.Count == 0) return null;
            if (_throwOrder[_throwOrderIdx] != clientId) return null;
            return _activeStone;
        }

        /// <summary>
        /// True while the round controller is in a state where stones
        /// can be released — gates spin-curl + sweep + invalid-touch
        /// effects so they don't fire pre-game or during cleanup.
        /// </summary>
        public static bool IsRunning => _state == GlobalState.Running || _state == GlobalState.Settling;

        // ── Public API ──────────────────────────────────────────────────

        public static void Start(IList<ulong> participantIds)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != GlobalState.Idle)
            {
                if (participantIds != null)
                    foreach (var id in participantIds) Feedback(id, "A curling minigame is already running.");
                return;
            }
            if (participantIds == null || participantIds.Count == 0)
            {
                Debug.LogWarning("[OWP] CurlingDuel.Start — empty participant list.");
                return;
            }

            _players.Clear();
            _memberOrder.Clear();
            var pm = GameApi.Players;
            int idx = 0;
            foreach (var id in participantIds)
            {
                if (_players.ContainsKey(id)) continue;
                if (_players.Count >= MaxPlayers) break;
                Player p = pm?.GetPlayerByClientId(id);
                if (p == null)
                {
                    Debug.LogWarning("[OWP] CurlingDuel.Start — no player for clientId " + id + ".");
                    continue;
                }
                _players[id] = new Entry
                {
                    ClientId = id,
                    Name = p.Username != null ? p.Username.ToString() : "Player",
                    // Team-A vs Team-B assignment snapshot — first two
                    // join → Team A (0), next two → Team B (1).  Snapshot
                    // here so a member re-ordering can't shuffle teams
                    // after launch.
                    Team = idx < 2 ? 0 : 1,
                    ThrowsRemaining = ThrowsPerPlayer,
                };
                _memberOrder.Add(id);
                idx++;
            }
            if (_players.Count == 0)
            {
                Debug.LogWarning("[OWP] CurlingDuel.Start aborted — no resolvable players.");
                return;
            }
            PlayerRecords.CacheIdentities(_players.Keys);
            _curlingMmrEligible = _players.Count == 4;

            // Pick the round format from participant count.
            switch (_players.Count)
            {
                case 1:  _format = Format.Solo;  break;
                case 2:  _format = Format.Duel;  break;
                case 3:  _format = Format.FFA;   break;
                default: _format = Format.Teams; break;
            }

            // Derive the round shape from the format.  Always sums to
            // ThrowsPerPlayer total rocks; more players ⇒ fewer rocks per
            // round (so a round isn't a 16-throw slog) ⇒ more scored rounds.
            switch (_format)
            {
                case Format.FFA:   _rocksPerRound = 2; break;   // 3p → 2 rounds
                case Format.Teams: _rocksPerRound = 1; break;   // 4p → 4 rounds
                default:           _rocksPerRound = ThrowsPerPlayer; break; // solo/duel → single end
            }
            _totalRounds = Mathf.Max(1, ThrowsPerPlayer / _rocksPerRound);
            _roundNumber = 1;
            _lastRoundResultText = null;

            // Snapshot StandPos on each entry — idx-based assignment
            // across LobbySpots so all four players land at distinct
            // pre-spaced positions, matching darts and skeeball.
            // (Earlier Teams-specific "teammates share a stand"
            // policy was retired alongside the move to the shared
            // 8-spot pattern; throw rotation still pairs by team in
            // Teams format.)
            AssignStands();

            BuildThrowOrder();

            // Seed each participant's per-round rock count for round 1.
            foreach (var e in _players.Values) e.RoundThrowsRemaining = _rocksPerRound;

            // Reassign vanilla hockey teams so jerseys colour-match rocks —
            // only in the 4-player Teams (2v2) format, where the HUD also
            // collapses to side totals.  Duel rocks are already made
            // distinct blue/red via the curling-internal team in
            // ResolveStoneColorForThrower without touching the players'
            // real teams; FFA/Solo have no two-sided split.  Done BEFORE
            // the teleport below so any respawn the team flip triggers is
            // immediately corrected by the stand teleport.
            if (_format == Format.Teams)
                AssignVanillaTeamsForCurling();

            // (Removed SnapshotAndForceScales.)  The previous design
            // switched every participant to a Custom preset so newly-
            // spawned per-player pucks would inherit the curling stone
            // scale / mass.  That path had a Vanilla-preset bug:
            // ConfigPresets.Get(Vanilla) returns null, so the cloned
            // forced bundle had every field zeroed except PuckScale +
            // PuckMass — including StickMass, MaxForwardsSpeed, body /
            // skate / hover tuning.  Applying that Custom preset
            // through ReapplyForClient broke the participant's body
            // (no movement), stick (mass=0), and ground hover (fall
            // through floor) for the whole round.
            //
            // The stone's mass + scale are written DIRECTLY in
            // SpawnNextStone (stone.Rigidbody.mass = ForcedPuckMass,
            // stone.transform.localScale = ForcedPuckScale), so the
            // preset switch was redundant anyway — every stone already
            // gets the right physics regardless of the thrower's
            // configured preset.

            // Teleport everyone to their thrower stand (alternating A/B
            // pair) and block /owp_spawn for the duration — the
            // controller spawns fresh stones itself.
            TeleportParticipants();

            // Despawn every participant's existing per-player puck —
            // the round is curling-only and a leftover standard puck
            // floating next to the stand would confuse "which one is
            // my stone" and re-trigger contact stamping when bumped.
            // Re-spawned in FinalizeDuel.
            foreach (var entry in _players.Values)
                PerPlayerConfigManager.DespawnPuckFor(entry.ClientId);

            // Block /owp_spawn for THE PARTICIPANTS ONLY — bystanders
            // practising on the rink keep full puck-spawn access.
            var blockedIds = new List<ulong>(_players.Count);
            foreach (var entry in _players.Values) blockedIds.Add(entry.ClientId);
            PerPlayerConfigManager.SetSpawnBlockedFor(LobbyKind.CurlingDuel, blockedIds);

            _state                    = GlobalState.Running;
            _startTimeAbs             = Time.time;
            _throwOrderIdx            = 0;
            _activeStone              = null;
            _activeStoneSpawnedAtAbs  = 0f;
            _settleTimeoutAbs         = 0f;
            _resultsEndAbs            = 0f;
            _outOfAreaCancelAtAbs     = 0f;
            _nextHudBroadcastAbs      = Time.time + HudBroadcastInterval;
            _roundPucks.Clear();
            _stoneThrower.Clear();
            _stoneRestStartAbs.Clear();
            _stoneLabelText.Clear();
            _lastShotInfo             = null;
            _lastShotInfoUntilAbs     = 0f;
            _advanceQueued            = false;

            // Spawn the first thrower's stone.  Subsequent stones are
            // spawned in TickThrowFlow once the previous one settles.
            SpawnStoneForActiveThrower();

            try { OpenWorldNetworkSync.SetActivityActive(LobbyKind.CurlingDuel, true); } catch { }

            string opener;
            if (_format == Format.Solo)
                opener = "Curling practice. 4 throws — see how close you can land them.";
            else if (_totalRounds > 1)
                opener = "Curling started. " + _totalRounds + " rounds · "
                         + _rocksPerRound + (_rocksPerRound == 1 ? " rock" : " rocks")
                         + " each per round · closest scores.";
            else
                opener = "Curling started. " + ThrowsPerPlayer + " rocks each, one end.";
            Announce(opener);
            BroadcastHud(Time.time);

            // Brief start tip on each participant's HUD.  /owp_spawn is a
            // do-over of the un-thrown stone here (CurlingDuel.HandleSpawnRequest),
            // so the popup phrases it as "reset your stone" client-side.
            foreach (var id in _players.Keys)
                OpenWorldNetworkSync.Server_AnnounceRespawnTip(
                    id, (byte)LobbyKind.CurlingDuel);
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle)
            {
                Feedback(callerId, "No curling minigame running.");
                return;
            }
            bool isParticipant = _players.ContainsKey(callerId);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isParticipant && !isAdmin)
            {
                Feedback(callerId, "Only a participant or admin can cancel.");
                return;
            }

            Announce("Curling minigame cancelled.");
            if (!isParticipant) Feedback(callerId, "Curling minigame cancelled.");
            FinalizeDuel();
        }

        public static void ForceCancel()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            Announce("Curling minigame cancelled (world teardown).");
            FinalizeDuel();
        }

        /// <summary>
        /// Player-initiated /owp_spawn during curling — a DO-OVER of the
        /// active thrower's UN-THROWN stone only.  If it's your turn and
        /// your stone is still sitting at the stand (not yet released),
        /// the stone is despawned and a fresh one spawned, at no throw
        /// cost.  Once you've RELEASED a stone (it has left the queue),
        /// this is a no-op — the alternating rotation, auto-spawn, and
        /// house scoring all stay exactly as they were.  Routed from the
        /// /owp_spawn command handler; returns true if a stone was
        /// re-spawned.
        /// </summary>
        public static bool HandleSpawnRequest(Player player)
        {
            if (!NetworkRoles.IsServer || player == null) return false;
            if (_state != GlobalState.Running) return false;
            ulong clientId = player.OwnerClientId;
            // Only the active thrower, and only before they've released.
            if (_throwOrder.Count == 0 || _throwOrder[_throwOrderIdx] != clientId) return false;
            if (_activeStone == null) return false;
            if (!_players.TryGetValue(clientId, out var entry)) return false;
            var extras = _activeStone.GetComponent<PuckExtras>();
            if (extras != null && extras.Released)
            {
                Feedback(clientId, "Can't reset — your stone's already away.");
                return false;
            }

            // Hop the thrower's cached stand to whichever LobbySpot is
            // closest to where they actually are now — matches the
            // darts/skeeball /owp_spawn nearest-stand pattern so a
            // thrower can switch slots mid-round by walking and the
            // fresh stone respawns next to them rather than back at
            // their original slot.
            entry.StandPos = NearestLobbySpotTo(player);

            // Drop the un-thrown stone from the per-stone maps + despawn
            // it, refund the throw it consumed on spawn, then spawn a
            // fresh stone (which re-consumes the throw) — net zero throw
            // cost, so a do-over doesn't burn one of your 4.
            Puck old = _activeStone;
            _roundPucks.Remove(old);
            _stoneThrower.Remove(old);
            _stoneRestStartAbs.Remove(old);
            _stoneLabelText.Remove(old);
            _activeStone = null;
            entry.ThrowsRemaining++;
            entry.RoundThrowsRemaining++;
            try { TryDespawnPuck(old); }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel do-over despawn failed: " + ex.Message); }

            SpawnStoneForActiveThrower();
            _nextHudBroadcastAbs = 0f;
            return true;
        }

        // Walk LobbySpots and return the slot whose XZ distance to the
        // player's body is smallest.  Fail-safe: defaults to slot 0
        // when the body lookup misses.  Mirrors SkeeballDuel.NearestStandTo
        // and DartsDuel.NearestStandTo so the three minigames share
        // the same nearest-stand convention.
        private static Vector3 NearestLobbySpotTo(Player player)
        {
            if (player == null || player.PlayerBody == null) return LobbySpots[0];
            Vector3 bp = player.PlayerBody.transform.position;
            Vector3 best = LobbySpots[0];
            float bestSq = float.MaxValue;
            for (int i = 0; i < LobbySpots.Length; i++)
            {
                Vector3 s = LobbySpots[i];
                float dx = bp.x - s.x;
                float dz = bp.z - s.z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestSq) { bestSq = d2; best = s; }
            }
            return best;
        }

        // <paramref name="voluntary"/> = forfeit via the play-area LEAVE
        // prompt rather than a hard disconnect; only the announce wording
        // differs from a real drop.
        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            if (!_players.TryGetValue(clientId, out var leaving)) return;

            // (Snapshot restore removed alongside SnapshotAndForceScales —
            // the stone properties are written directly in SpawnNextStone,
            // so the preset never gets mutated and there's nothing to
            // restore on disconnect.)

            string leavingName = leaving.Name;
            // Clear the leaver's HUD BEFORE pulling them from _players.
            // FinalizeDuel and BroadcastHudThrottled both iterate _players,
            // so once removed the leaver would never receive the teardown —
            // a player who switched to spectator (or soft-disconnected)
            // mid-round, most visibly during the FINAL results linger, would
            // keep the curling score / FINAL banner stuck on screen forever.
            // Mirrors DartsDuel.OnClientDisconnect.
            try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
            _players.Remove(clientId);

            if (_players.Count == 0)
            {
                FinalizeDuel();
                return;
            }

            // Drop them from the throw rotation and adjust the index so
            // the next active thrower is still pointed-at.
            int idx = _throwOrder.IndexOf(clientId);
            if (idx >= 0)
            {
                bool wasCurrent = (idx == _throwOrderIdx);
                _throwOrder.RemoveAt(idx);
                if (_throwOrder.Count == 0)
                {
                    _throwOrderIdx = 0;
                }
                else
                {
                    if (idx < _throwOrderIdx) _throwOrderIdx--;
                    if (_throwOrderIdx >= _throwOrder.Count) _throwOrderIdx = 0;
                    // If the leaver was mid-throw, drop their un-released
                    // stone so they can't keep shooting it after leaving,
                    // then hand the turn to the next player.
                    if (wasCurrent && _state == GlobalState.Running)
                    {
                        DespawnActiveStoneIfUnreleased();
                        // The index fixup above already points at the NEXT
                        // thrower (the slot the leaver vacated, wrapped).
                        // AdvanceThrower advances +1 first, so step back one so
                        // it lands ON that thrower rather than skipping them,
                        // while still applying its skip-empties / settle logic.
                        int n = _throwOrder.Count;
                        _throwOrderIdx = (_throwOrderIdx - 1 + n) % n;
                        AdvanceThrower();
                    }
                }
            }

            Announce(leavingName + (voluntary ? " left the game." : " disconnected."));
            _nextHudBroadcastAbs = 0f;
        }

        // ── Update loop ─────────────────────────────────────────────────

        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            float now = Time.time;

            if (_state == GlobalState.Running || _state == GlobalState.Settling)
            {
                // Out-of-area auto-cancel.  Centre is the sheet midpoint
                // (thrower stand ↔ house) so a player following their
                // stone toward the house isn't penalised.
                if (AllParticipantsOutOfArea())
                {
                    if (_outOfAreaCancelAtAbs <= 0f)
                    {
                        _outOfAreaCancelAtAbs = now + OutOfAreaGracePeriod;
                        _nextHudBroadcastAbs  = 0f;
                    }
                    else if (now >= _outOfAreaCancelAtAbs)
                    {
                        Announce("Curling minigame cancelled. Everyone left the sheet.");
                        FinalizeDuel();
                        return;
                    }
                }
                else if (_outOfAreaCancelAtAbs > 0f)
                {
                    _outOfAreaCancelAtAbs = 0f;
                    _nextHudBroadcastAbs  = 0f;
                }
            }

            // Per-stone tick — release detection, spin-curl, sweep.
            TickStones(now);

            // Keep the floating "<thrower> · <dist>m" rock labels current as
            // stones move — a settled rock nudged by a later throw re-reads
            // its distance live.  Only in the active phases, where stones can
            // still move (Ending just lingers the static result).
            if (_state == GlobalState.Running || _state == GlobalState.Settling)
                RefreshStoneLabels();

            if (_state == GlobalState.Running)
            {
                TickThrowFlow(now);
                BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.Settling)
            {
                bool allSettled = AllStonesSettled(now);
                if (allSettled || now >= _settleTimeoutAbs)
                {
                    if (!allSettled)
                        Debug.LogWarning("[OWP] CurlingDuel settle timeout — force-scoring after "
                                         + MaxSettleSec + "s.");
                    EndRound();
                }
                BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.RoundBreak)
            {
                // Linger on the scored sheet, then sweep clear + next round.
                if (now >= _resultsEndAbs) { StartNextRound(); return; }
                BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.Ending)
            {
                if (now >= _resultsEndAbs) { FinalizeDuel(); return; }
                BroadcastHudThrottled(now);
            }
        }

        /// <summary>
        /// Hook fired from <see cref="StickPuckContactModifier"/> on
        /// every server-observed stick→puck contact.  Applies the
        /// "touched after release" rule to curling stones — flips
        /// <see cref="PuckExtras.Invalid"/> on first post-release
        /// contact and HUD-flashes the offending player.  No-op for
        /// non-curling pucks and outside an active round.
        /// </summary>
        public static void OnStickPuckContact(Puck puck, PuckExtras extras, ulong stickPlayerId, float now)
        {
            if (extras == null) return;
            if (!IsRunning) return;
            if (!extras.IsCurlingStone) return;
            if (extras.Invalid) return;
            // Pre-release contact is the throw itself — ignored.
            if (!extras.Released) return;
            // Release-grace covers the thrower's own follow-through
            // (stick grazing the stone for a few frames as it leaves
            // the queue).
            if (now - extras.ReleasedAtAbs < ReleaseGraceSec) return;
            // Only a participant's stick invalidates a stone.  Released
            // stones are locked stick-untouchable for everyone (see
            // PuckPlayerCollisionLock), so a bystander shouldn't reach
            // this path at all — but if one ever does, a non-participant
            // brush must NOT kill the thrower's rock (that would be a
            // free grief).  Bystanders have zero effect on the round.
            if (!IsParticipant(stickPlayerId)) return;

            extras.Invalid = true;

            string offendingName = ResolveName(stickPlayerId);
            Debug.Log("[OWP] CurlingDuel — stone invalidated by post-release touch from "
                      + offendingName + " — despawning.");

            // HUD flash on the toucher.  The owner of the stone (the
            // original thrower) gets the same flash so they understand
            // why their stone just vanished.
            if (_players.TryGetValue(stickPlayerId, out var toucher))
                toucher.InvalidFlashUntilAbs = now + InvalidFlashSec;

            // Owner lookup goes through _stoneThrower (the standard
            // owner registry doesn't track our stones).  Works for any
            // released stone — old ones still on the sheet AND the
            // currently-in-flight one — so a stick brushing a
            // previously-thrown stone credits the right thrower.
            if (_stoneThrower.TryGetValue(puck, out var throwerId)
                && throwerId != stickPlayerId
                && _players.TryGetValue(throwerId, out var thrower))
            {
                thrower.InvalidFlashUntilAbs = now + InvalidFlashSec;
            }

            // Despawn the invalid stone immediately.  The original
            // spec parked it on the sheet for blocking, but in practice
            // a dead stone just confused players — clearing it makes
            // the on-sheet state read as "valid colour-tinted stones
            // only".  Remove from every per-stone map so the cleanup
            // and ownership lookups don't trip on a stale entry.  If
            // this stone was the active one, queue a rotation advance
            // so the thrower's throw is consumed (no free re-throw
            // for an invalidated stone).
            _roundPucks.Remove(puck);
            _stoneRestStartAbs.Remove(puck);
            _stoneThrower.Remove(puck);
            _stoneLabelText.Remove(puck);
            if (_activeStone == puck)
            {
                _activeStone   = null;
                _advanceQueued = true;
            }
            try { TryDespawnPuck(puck); }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel invalid-stone despawn failed: " + ex.Message); }

            _nextHudBroadcastAbs = 0f;
        }

        // ── Internals: throw flow + state machine ───────────────────────

        // Wallclock the active stone last passed the queue gate.  Used
        // to know when to advance to the next thrower.
        private static float _activeStoneSettleStartAbs;

        private static void TickThrowFlow(float now)
        {
            // Drain a queued rotation advance from the contact-modifier
            // path (active stone got invalidated mid-flight).  The
            // throw is consumed; capture the dead-stone summary too so
            // the HUD between-attempt info shows "INVALID" instead of
            // a stale prior line.
            if (_advanceQueued)
            {
                _advanceQueued = false;
                bool fellOff = _advanceFellOff;
                _advanceFellOff = false;
                CaptureLastShotInfo(/*invalidated*/!fellOff, fellOff, Vector3.zero, now);
                AdvanceThrower();
                return;
            }

            // No active stone → spawn the next thrower's stone.
            if (_activeStone == null || _activeStone.Rigidbody == null)
            {
                SpawnStoneForActiveThrower();
                return;
            }

            // If the active stone has been released AND comes to rest,
            // advance to the next thrower.  Stones that haven't been
            // released yet (player still holding) keep the rotation
            // parked — players take their time, up to ThrowClockSec.
            var extras = _activeStone.GetComponent<PuckExtras>();
            if (extras == null) return;
            if (!extras.Released)
            {
                // Shot-clock timeout — afk-at-the-stand forfeits the
                // throw.  Despawn the unreleased stone, capture an
                // INVALID-style summary, and queue a rotation advance.
                // ThrowsRemaining was already decremented on spawn, so
                // the throw is consumed.
                if (_activeStoneSpawnedAtAbs > 0f
                    && now - _activeStoneSpawnedAtAbs > ThrowClockSec)
                {
                    if (_throwOrder.Count > 0
                        && _players.TryGetValue(_throwOrder[_throwOrderIdx], out var afk))
                        Announce(afk.Name + " ran out the shot clock — throw forfeited.");
                    Puck stale = _activeStone;
                    _roundPucks.Remove(stale);
                    _stoneRestStartAbs.Remove(stale);
                    _stoneThrower.Remove(stale);
                    _stoneLabelText.Remove(stale);
                    _activeStone = null;
                    CaptureLastShotInfo(/*invalidated*/true, /*fellOff*/false, Vector3.zero, now);
                    try { TryDespawnPuck(stale); }
                    catch (System.Exception ex)
                    { Debug.LogWarning("[OWP] CurlingDuel shot-clock despawn failed: " + ex.Message); }
                    AdvanceThrower();
                }
                return;
            }

            bool atRest = IsStoneAtRest(_activeStone, now);
            if (!atRest)
            {
                _activeStoneSettleStartAbs = 0f;
                return;
            }

            // Stones-at-rest "advance" trigger: short hysteresis so a
            // stone that's still rolling between two surfaces doesn't
            // bounce the rotation forward early.
            if (_activeStoneSettleStartAbs <= 0f)
                _activeStoneSettleStartAbs = now;
            if (now - _activeStoneSettleStartAbs < SettleHoldSec) return;

            // Capture the per-stone result BEFORE we null out
            // _activeStone in AdvanceThrower — between-attempt feedback
            // line + chat announcement so players see what their throw
            // actually did (in-house at X.X m, out of house, etc.).
            CaptureLastShotInfo(/*invalidated*/false, /*fellOff*/false, _activeStone.Rigidbody.position, now);

            // Float a "<thrower> · <dist>m" label over the settled stone for
            // the rest of the round (auto-clears when the stone despawns at
            // teardown).  Only valid, on-sheet stones get one — invalid /
            // off-sheet throws have no rock left to label.
            EmitStoneLabel(_activeStone);

            // Active stone settled → advance.  If the current thrower is
            // out of throws (this WAS their 4th), the rotation handles
            // that by ending the round once everyone's empty.
            AdvanceThrower();
        }

        /// <summary>
        /// Build the between-attempt info line for the just-finished
        /// stone — thrower name + distance + house status — and
        /// announce it.  Reads <see cref="_throwOrderIdx"/>'s currently
        /// active player as the thrower (the rotation hasn't moved yet
        /// — AdvanceThrower is called immediately after this).
        /// Distance is XZ to the button.  Invalidated stones get a
        /// dedicated INVALID message rather than a distance readout.
        /// </summary>
        private static void CaptureLastShotInfo(bool invalidated, bool fellOff, Vector3 stonePos, float now)
        {
            if (_throwOrder.Count == 0) return;
            ulong throwerId = _throwOrder[_throwOrderIdx];
            string name = _players.TryGetValue(throwerId, out var e) ? e.Name : "Player";
            string viewerName = (_format == Format.Solo) ? "YOUR" : (name + "'s");

            string info;
            if (fellOff)
            {
                info = "<color=#FF5252>" + viewerName + " stone OFF THE SHEET</color>";
                Announce(name + "'s stone fell off the sheet — throw lost.");
                // Brief "INVALID" pop over the thrower — the stone's gone, so
                // there's no rock to label; it shows over them for ~a second.
                EmitFailPop(throwerId);
            }
            else if (invalidated)
            {
                info = "<color=#FF5252>" + viewerName + " stone INVALID</color>";
                Announce(name + "'s stone was invalidated (touched after release).");
                EmitFailPop(throwerId);
            }
            else
            {
                float dist = XZDistanceToHouseCenter(stonePos);
                bool inHouse = dist <= HouseRadius;
                if (inHouse)
                {
                    info = "<color=#33FF66>" + viewerName + " stone IN HOUSE · "
                         + dist.ToString("0.0") + "m from button</color>";
                    Announce(name + "'s stone IN HOUSE — " + dist.ToString("0.0") + "m from button.");
                }
                else
                {
                    info = "<color=#FFD43B>" + viewerName + " stone out of house · "
                         + dist.ToString("0.0") + "m</color>";
                    Announce(name + "'s stone out of house (" + dist.ToString("0.0") + "m).");
                }
            }
            _lastShotInfo         = info;
            _lastShotInfoUntilAbs = now + LastShotInfoSec;
        }

        /// <summary>
        /// Float a persistent "&lt;thrower&gt; · &lt;dist&gt;m" label over a
        /// just-settled stone — green if it's in the house, yellow if not,
        /// matching the HUD between-attempt palette.  The label follows the
        /// stone and auto-clears when the stone despawns at round teardown,
        /// so there's no per-label bookkeeping here.
        /// </summary>
        /// <summary>
        /// Brief red "INVALID" pop over the thrower when their stone falls
        /// off the sheet or is invalidated — the stone itself is gone, so
        /// the label sits over the player for the default pop window.
        /// </summary>
        private static void EmitFailPop(ulong throwerId)
        {
            var pm = GameApi.Players;
            Player p = pm != null ? pm.GetPlayerByClientId(throwerId) : null;
            Vector3 pos = (p != null && p.PlayerBody != null)
                ? p.PlayerBody.transform.position : Vector3.zero;
            try
            {
                OpenWorldNetworkSync.PopOverHead(throwerId, pos, "INVALID",
                    new Color(1f, 0.32f, 0.32f));
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel fail-pop failed: " + ex.Message); }
        }

        private static void EmitStoneLabel(Puck stone)
        {
            if (stone == null || stone.Rigidbody == null) return;
            // Resolve the owner from the per-stone map — NOT the current
            // thrower — so the label stays correct for ANY stone, including an
            // old one being re-labelled live after a later throw knocks it.
            if (!_stoneThrower.TryGetValue(stone, out var throwerId)) return;
            string name = _players.TryGetValue(throwerId, out var e) ? e.Name : "Player";
            float dist = XZDistanceToHouseCenter(stone.Rigidbody.position);
            bool  inHouse = dist <= HouseRadius;
            Color c = inHouse ? new Color(0.40f, 1f, 0.55f) : new Color(1f, 0.85f, 0.35f);
            // Teams hides names (rocks are already team-coloured) — the
            // label is just the distance; other formats keep the thrower.
            string text = (_format == Format.Teams)
                ? dist.ToString("0.0") + "m"
                : name + " · " + dist.ToString("0.0") + "m";
            // Skip the resend when nothing visible changed: the client-side
            // label already follows the rock's transform every frame, so only
            // a change in the distance text / colour needs a network update.
            if (_stoneLabelText.TryGetValue(stone, out var prev) && prev == text)
                return;
            _stoneLabelText[stone] = text;
            try
            {
                OpenWorldNetworkSync.SetPuckLabel((ushort)stone.NetworkObjectId,
                    stone.Rigidbody.position, text, c, 0f);
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel stone-label failed: " + ex.Message); }
        }

        /// <summary>
        /// Re-read distance and resend the label for every stone that should
        /// carry one, whenever its value changed.  Called each Running/Settling
        /// tick so:
        ///   • the live thrown rock shows its distance counting down as it
        ///     travels — labelled the moment it's released;
        ///   • a settled rock disturbed by a later throw updates its "<dist>m"
        ///     live, and a previously-settled rock that gets hit shows its new
        ///     distance.
        /// A stone still held at the stand (not yet released) stays label-free,
        /// and EmitStoneLabel's text dedup keeps the resend cheap.
        /// </summary>
        private static void RefreshStoneLabels()
        {
            // Iterate the round-puck list (not _stoneLabelText) so EmitStoneLabel
            // mutating the label-text map mid-loop can't invalidate the enumerator.
            for (int i = 0; i < _roundPucks.Count; i++)
            {
                Puck stone = _roundPucks[i];
                if (stone == null || stone.Rigidbody == null) continue;
                // Already-labelled stones always refresh; a not-yet-labelled
                // stone only starts once it's been released (the in-flight
                // rock) — stones sitting at the stand get no label.
                if (!_stoneLabelText.ContainsKey(stone))
                {
                    var ex = stone.GetComponent<PuckExtras>();
                    if (ex == null || !ex.Released) continue;
                }
                EmitStoneLabel(stone);
            }
        }

        // Drop the active thrower's stone if it hasn't been released yet —
        // used when the current thrower leaves so their un-thrown stone
        // doesn't linger at the stand still shootable by them.  An already-
        // released stone is away on the sheet and is left as a completed
        // throw.  Clears it from every per-stone map (mirrors the other
        // despawn sites) so cleanup / scoring / labels don't trip on it.
        private static void DespawnActiveStoneIfUnreleased()
        {
            if (_activeStone == null) return;
            var extras = _activeStone.GetComponent<PuckExtras>();
            if (extras != null && extras.Released) return;  // already thrown — leave it
            Puck stone = _activeStone;
            _activeStone = null;
            _roundPucks.Remove(stone);
            _stoneThrower.Remove(stone);
            _stoneRestStartAbs.Remove(stone);
            _stoneLabelText.Remove(stone);
            try { TryDespawnPuck(stone); }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel leaver-stone despawn failed: " + ex.Message); }
        }

        private static void AdvanceThrower()
        {
            _activeStone = null;
            _activeStoneSettleStartAbs = 0f;

            // Find the next player with a rock left THIS ROUND.  After at
            // most _throwOrder.Count steps, either we land on someone with
            // a rock left or we conclude the round is done.
            int attempts = 0;
            while (attempts <= _throwOrder.Count)
            {
                _throwOrderIdx = (_throwOrderIdx + 1) % Mathf.Max(1, _throwOrder.Count);
                if (_throwOrder.Count == 0) break;
                ulong nextId = _throwOrder[_throwOrderIdx];
                if (_players.TryGetValue(nextId, out var e) && e.RoundThrowsRemaining > 0)
                {
                    // Force HUD push so the new turn indicator lands the
                    // same tick.
                    _nextHudBroadcastAbs = 0f;
                    return;
                }
                attempts++;
            }

            // Everyone's thrown their rocks for this round — enter the
            // settle window before scoring it.
            EnterSettleWindow();
        }

        private static void EnterSettleWindow()
        {
            _state            = GlobalState.Settling;
            _settleTimeoutAbs = Time.time + MaxSettleSec;
            _nextHudBroadcastAbs = 0f;
        }

        private static bool IsStoneAtRest(Puck puck, float now)
        {
            if (puck == null || puck.Rigidbody == null) return true;
            var rb = puck.Rigidbody;
            float lin = rb.linearVelocity.magnitude;
            float ang = rb.angularVelocity.magnitude;
            if (lin > SettleLinearSpeed || ang > SettleAngularSpeed)
            {
                _stoneRestStartAbs.Remove(puck);
                return false;
            }
            if (!_stoneRestStartAbs.TryGetValue(puck, out var start))
            {
                _stoneRestStartAbs[puck] = now;
                return false;
            }
            return now - start >= SettleHoldSec;
        }

        private static bool AllStonesSettled(float now)
        {
            foreach (var puck in _roundPucks)
            {
                if (puck == null || puck.Rigidbody == null) continue;
                if (!IsStoneAtRest(puck, now)) return false;
            }
            return true;
        }

        // ── Internals: stone spawn / teleport ───────────────────────────

        private static void SpawnStoneForActiveThrower()
        {
            if (_throwOrder.Count == 0) return;
            ulong activeId = _throwOrder[_throwOrderIdx];
            if (!_players.TryGetValue(activeId, out var entry)) return;
            if (entry.RoundThrowsRemaining <= 0)
            {
                // Out-of-rocks-this-round on a spawn request — advance to
                // find someone who still has a rock this round (or end the
                // round if everyone's thrown their allotment).
                AdvanceThrower();
                return;
            }

            var pm = GameApi.Players;
            Player p = pm?.GetPlayerByClientId(activeId);
            if (p == null) return;

            // Spawn position: prefer the thrower's own /owp_spawn location
            // — in front of their body, exactly where a normal puck appears
            // in darts/skeeball — so the stone lands next to wherever the
            // player is actually standing instead of snapping back to the
            // fixed stand.  Falls back to the cached stand when the player
            // is outside the curling queue (see ResolveStoneSpawnPos).
            Vector3 spawnPos = ResolveStoneSpawnPos(p, activeId);

            var pkm = GameApi.Find<PuckManager>();
            if (pkm == null) return;
            Puck stone = GameApi.SpawnPuck(spawnPos, Quaternion.identity, false);
            if (stone == null) return;

            if (stone.Rigidbody != null)
            {
                stone.Rigidbody.linearVelocity = Vector3.zero;
                stone.Rigidbody.angularVelocity = Vector3.zero;
                // Curling stones are spawned through PuckManager directly
                // (not via PerPlayerConfigManager.EnsurePuckFor) so the
                // per-player preset's PuckMass override doesn't get
                // applied — the apply path resolves the owner via the
                // _pucks registry and these stones aren't in it.  Set
                // mass directly so stone-on-stone collisions transfer
                // the "pop" momentum the round wants.
                stone.Rigidbody.mass = ForcedPuckMass;
            }
            stone.transform.localScale = Vector3.one * ForcedPuckScale;

            // Mark as a curling stone so the spin-curl / sweep / invalid-
            // touch ticks pick it up.  Lazy-add the extras.
            var extras = stone.GetComponent<PuckExtras>();
            if (extras == null) extras = stone.gameObject.AddComponent<PuckExtras>();
            extras.IsCurlingStone        = true;
            extras.Released              = false;
            extras.Invalid               = false;
            extras.CurlingSweepTimeUsed  = 0f;

            // Once the stone crosses out of the thrower's queue area,
            // PuckPlayerCollisionLock makes it body-untouchable for
            // every player so nobody can bump it into the house.
            PuckPlayerCollisionLock.MarkPuckForActivity(stone, LobbyKind.CurlingDuel);

            // Tint by the THROWER's vanilla PlayerTeam (Blue / Red)
            // rather than the curling-internal Team-A/B slot index.
            // The slot index alternates by membership order so two
            // players on the same vanilla team used to get one blue
            // and one red stone — confusing in a co-op duel where the
            // user expects "all my team's stones look the same".
            // Falls back to a neutral grey for spectator / team-None
            // throwers so the stone is still visible.
            // Side drives BOTH the fallback tint and the custom stone skin so
            // they can never disagree (1 = blue, 2 = red, 0 = neutral).
            int stoneSide = ResolveStoneSideForThrower(activeId);
            Color teamColor = ResolveStoneColorForThrower(activeId);

            // Blue / red throwers get the custom curling-stone skin texture,
            // which OVERRIDES any puck reskin the player runs (ToasterReskin
            // etc.) — a self-asserting component keeps it on for the stone's
            // life and auto-restores when the stone despawns at round end.
            // Neutral throwers (spectator / team-None) fall back to the team
            // tint.  The skin byte is sent to clients regardless of whether
            // OUR local texture loaded — each peer applies its own asset.
            byte skin = (byte)stoneSide;
            if (stoneSide != 0 && CurlingStoneSkin.HasTextureFor(stoneSide))
                CurlingStoneSkin.Apply(stone, stoneSide);
            else
                TintColor(stone, teamColor);

            // Replicate the visual to clients — material.color / texture and
            // transform.localScale never propagate through Puck's
            // NetworkObject sync, so dedicated-server clients would
            // otherwise see a default white default-size puck.
            try
            {
                OpenWorldNetworkSync.BroadcastCurlingStoneVisual(
                    (ushort)stone.NetworkObjectId, teamColor, ForcedPuckScale, skin);
            }
            catch { /* visual replication is cosmetic */ }

            _activeStone               = stone;
            _activeStoneSettleStartAbs = 0f;
            _activeStoneSpawnedAtAbs   = Time.time;
            _roundPucks.Add(stone);
            // Stone → thrower mapping is the ONLY way to know who owns
            // a curling stone — they bypass the standard
            // PerPlayerConfigManager registry.  Scoring + invalid-touch
            // both read this back.
            _stoneThrower[stone]       = activeId;

            entry.ThrowsRemaining--;
            entry.RoundThrowsRemaining--;
            _nextHudBroadcastAbs = 0f;
        }

        /// <summary>
        /// Snapshot each participant's thrower stand onto Entry.StandPos
        /// in stable order (uses <see cref="_memberOrder"/>, not
        /// Dictionary enumeration which is undocumented-stable on
        /// .NET Framework).  Idx-based assignment across
        /// <see cref="LobbySpots"/> — matches darts and skeeball so
        /// every minigame spreads participants the same way.  Each
        /// player gets a unique pre-spaced spot; no per-slot lateral
        /// offset needed.  Team-grouped stand sharing was removed
        /// alongside the move to the shared 8-spot pattern; the throw
        /// rotation in <see cref="BuildThrowOrder"/> still pairs by
        /// <see cref="Entry.Team"/> in Teams format, so play order
        /// stays correct even though physical positions don't pair.
        /// </summary>
        private static void AssignStands()
        {
            for (int i = 0; i < _memberOrder.Count; i++)
            {
                ulong id = _memberOrder[i];
                if (!_players.TryGetValue(id, out var entry)) continue;
                entry.StandPos = LobbySpots[i % LobbySpots.Length];
            }
        }

        private static void TeleportParticipants()
        {
            var pm = GameApi.Players;
            if (pm == null) return;
            for (int i = 0; i < _memberOrder.Count; i++)
            {
                ulong id = _memberOrder[i];
                if (!_players.TryGetValue(id, out var entry)) continue;
                Player p = pm.GetPlayerByClientId(id);
                if (p == null) continue;
                // Each player has a unique cached StandPos from
                // AssignStands; TeleportPlayerBodyTo aims facing
                // toward CurlingHouseCenter per-spot.
                TeleportPlayerBodyTo(p, entry.StandPos);
            }
        }

        private static Vector3 ResolveStandPos(ulong clientId)
        {
            // Reads the cached StandPos snapshotted at Start.  Fail-
            // safe default (slot 0) if the lookup misses, so a stray
            // call for a disconnected player doesn't NRE.
            if (_players.TryGetValue(clientId, out var entry))
                return entry.StandPos;
            return LobbySpots[0];
        }

        // How far in front of the thrower's body a fresh stone drops when
        // they're inside the queue — a touch shorter than the standard
        // 2.1 m puck spawn (ComputeSpawnInFrontPosition) because stones
        // are 1.5× scale and we want them to land clear of the queue
        // boundary so a fresh stone is never born already-"released".
        private const float StoneSpawnInFrontDist = 1.5f;

        /// <summary>
        /// Where a fresh stone spawns for <paramref name="activeId"/>.
        /// Mirrors how darts/skeeball drop a normal puck on /owp_spawn:
        /// if the thrower is standing inside the curling queue area, the
        /// stone appears in front of their body (their own /owp_spawn
        /// location) so it lands wherever they actually are.  The
        /// forward offset is bounds-checked against the queue volume —
        /// if projecting it forward would cross out of the queue (player
        /// facing away from the house, or right at the queue edge) we
        /// fall back to the cached stand rather than the body, so the
        /// stone can neither spawn past the release boundary nor be born
        /// overlapping the still-collidable player.  Outside the queue
        /// entirely we use the same stand fallback, 0.3 m back toward the
        /// queue so the player can step forward into the throw.
        /// </summary>
        private static Vector3 ResolveStoneSpawnPos(Player p, ulong activeId)
        {
            var body = p != null ? p.PlayerBody : null;
            if (body != null
                && QueueAreaRegistry.IsInsideArea(body.transform.position, LobbyKind.CurlingDuel))
            {
                Vector3 bodyPos = body.transform.position;
                Vector3 fwd = body.transform.forward; fwd.y = 0f;
                if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
                else fwd.Normalize();
                Vector3 inFront = bodyPos + fwd * StoneSpawnInFrontDist;
                // Honour the in-front point only while it stays inside the
                // queue.  If projecting forward crosses out (player at the
                // queue edge or facing away from the house) we deliberately
                // DON'T spawn at the body itself — a stone born overlapping
                // the still-collidable player body (the lock only fires
                // once a stone LEAVES the queue) gets ejected by the
                // physics solver and can shoot out of the queue, instantly
                // "releasing" it.  Fall through to the stand instead.
                if (QueueAreaRegistry.IsInsideArea(inFront, LobbyKind.CurlingDuel))
                {
                    // Stone rides at sheet height regardless of where the
                    // body transform origin sits (the pivot is ~1 m up).
                    inFront.y = ActivityTeleports.CurlingHouseCenter.y + 0.4f;
                    return inFront;
                }
            }

            // Fallback: cached stand, 0.3 m back toward the back of the
            // queue.  Direction toward house is (house - stand) — that's
            // "forward" for the thrower.
            Vector3 standPos = ResolveStandPos(activeId);
            Vector3 toHouse  = ActivityTeleports.CurlingHouseCenter - standPos;
            toHouse.y = 0f;
            if (toHouse.sqrMagnitude < 1e-4f) toHouse = Vector3.forward;
            else toHouse.Normalize();
            Vector3 fallback = standPos - toHouse * 0.3f;
            fallback.y = standPos.y + 0.4f;
            return fallback;
        }

        private static void TeleportPlayerBodyTo(Player player, Vector3 pos)
        {
            if (player == null || player.PlayerBody == null) return;
            Vector3 lifted = pos + Vector3.up * 1f;
            // Face the house so the player is already aimed.
            Vector3 toHouse = ActivityTeleports.CurlingHouseCenter - pos;
            toHouse.y = 0f;
            Quaternion rot = toHouse.sqrMagnitude > 1e-4f
                ? Quaternion.LookRotation(toHouse.normalized)
                : Quaternion.identity;
            GameApi.TeleportPlayerBody(player.PlayerBody, lifted, rot);
        }

        // ── Internals: vanilla team reassignment ────────────────────────

        /// <summary>
        /// Force each participant's vanilla hockey team to match their
        /// curling-internal Team (0 → Blue, 1 → Red) so jerseys and rocks
        /// share a colour.  The flip is permanent — it is NOT reverted at
        /// teardown.  Uses the reflective
        /// Player.Server_SetGameState(phase?, team?, role?, delay?) entry
        /// point, passing ONLY the team so phase + role are left untouched
        /// (no forced respawn).  Server-only.
        /// </summary>
        private static void AssignVanillaTeamsForCurling()
        {
            var pm = GameApi.Players;
            if (pm == null) return;
            for (int i = 0; i < _memberOrder.Count; i++)
            {
                ulong id = _memberOrder[i];
                if (!_players.TryGetValue(id, out var entry)) continue;
                Player p = pm.GetPlayerByClientId(id);
                if (p == null) continue;
                PlayerTeam desired = entry.Team == 0 ? PlayerTeam.Blue : PlayerTeam.Red;
                if (p.Team == desired) continue;
                TrySetPlayerTeam(p, desired);
            }
        }

        // Reflectively invoke Player.Server_SetGameState with only the team
        // slot filled (the other three nullable args left null).  Looked up
        // by name + 4-arg arity rather than exact parameter types so the
        // call survives a Puck build that re-shapes the PlayerPhase /
        // PlayerRole enums — same defensive style as the Server_Teleport
        // calls elsewhere in the file.
        private static System.Reflection.MethodInfo _setGameStateMi;
        private static bool _setGameStateResolved;
        private static void TrySetPlayerTeam(Player p, PlayerTeam team)
        {
            if (p == null) return;
            try
            {
                if (!_setGameStateResolved)
                {
                    _setGameStateResolved = true;
                    foreach (var m in p.GetType().GetMethods())
                    {
                        if (m.Name == "Server_SetGameState" && m.GetParameters().Length == 4)
                        { _setGameStateMi = m; break; }
                    }
                    if (_setGameStateMi == null)
                        Debug.LogWarning("[OWP] CurlingDuel: Player.Server_SetGameState(4 args) "
                                         + "not found — team colour-coordination disabled.");
                }
                // Boxed PlayerTeam satisfies the Nullable<PlayerTeam> slot;
                // null leaves phase/role/delay unset so nothing else changes.
                _setGameStateMi?.Invoke(p, new object[] { null, team, null, null });
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel team set failed: " + ex.Message); }
        }

        // ── Internals: per-stone tick (release, spin, sweep) ────────────

        // Stone Y below this is considered "fell off the platform" —
        // the curling sheet sits at Y ≈ 0.34 and the drop-off floor
        // is at Y ≈ 0.07, so 0.20 is comfortably below the platform
        // but well above the drop-off.  A stone resting on the sheet
        // never reaches this Y; one tumbling off the edge does
        // within a frame or two of crossing.
        private const float FallOffY = 0.20f;

        private static void TickStones(float now)
        {
            float dt = Time.deltaTime;
            // Reverse iteration so InvalidateStoneAtIndex's removal
            // from _roundPucks doesn't shift indices we're about to
            // visit.  Without this, an invalidated stone earlier in
            // the list skipped the next stone's tick.
            for (int i = _roundPucks.Count - 1; i >= 0; i--)
            {
                Puck stone = _roundPucks[i];
                if (stone == null || stone.Rigidbody == null) continue;
                var extras = stone.GetComponent<PuckExtras>();
                if (extras == null || !extras.IsCurlingStone) continue;

                Vector3 pos = stone.Rigidbody.position;

                // Release detection — stone leaves its thrower's queue
                // volume.  Sticky: stays Released even on re-entry.
                // Tint is already team-coloured at spawn; release is a
                // state-machine flip only.
                if (!extras.Released)
                {
                    if (!QueueAreaRegistry.TryFindContaining(pos, out var k)
                        || k != LobbyKind.CurlingDuel)
                    {
                        extras.Released      = true;
                        extras.ReleasedAtAbs = now;
                    }
                }

                // Fall-off invalidation — stone dropped below the
                // curling sheet (off the platform's edge into the
                // void below).  Immediate invalidate + advance so
                // the thrower's turn is consumed and the next
                // player throws, instead of waiting for the settle
                // timeout while the stone tumbles into oblivion.
                if (extras.Released && !extras.Invalid && _state == GlobalState.Running
                    && pos.y < FallOffY)
                {
                    InvalidateStoneFellOff(stone, extras, now);
                    continue;
                }

                // Spin curl + sweep — only after release, while moving.
                if (extras.Released && !extras.Invalid && _state == GlobalState.Running)
                {
                    ApplySpinCurl(stone, dt);
                    ApplySweep(stone, extras, dt);
                }
            }
        }

        /// <summary>
        /// Same teardown shape as the post-release stick-touch
        /// invalid path: flag invalid, flash the thrower's HUD,
        /// remove from per-stone maps, advance the throw rotation
        /// if this was the active stone, despawn.  Only the thrower
        /// is flashed (no second party to credit, unlike the
        /// stick-touch case).
        /// </summary>
        private static void InvalidateStoneFellOff(Puck stone, PuckExtras extras, float now)
        {
            extras.Invalid = true;

            if (_stoneThrower.TryGetValue(stone, out var throwerId)
                && _players.TryGetValue(throwerId, out var thrower))
            {
                thrower.FellOffFlashUntilAbs = now + InvalidFlashSec;
                Debug.Log("[OWP] CurlingDuel — stone fell off the platform "
                          + "(thrower=" + thrower.Name + ") — despawning.");
            }
            else
            {
                Debug.Log("[OWP] CurlingDuel — stone fell off the platform "
                          + "(thrower unknown) — despawning.");
            }

            _roundPucks.Remove(stone);
            _stoneRestStartAbs.Remove(stone);
            _stoneThrower.Remove(stone);
            _stoneLabelText.Remove(stone);
            if (_activeStone == stone)
            {
                _activeStone   = null;
                _advanceQueued = true;
                _advanceFellOff = true;
            }
            try { TryDespawnPuck(stone); }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] CurlingDuel fall-off despawn failed: " + ex.Message); }

            _nextHudBroadcastAbs = 0f;
        }

        // Curl: lateral acceleration perpendicular to horizontal
        // velocity, scaled by world-Y angular velocity × linear speed.
        // World-Y not local-up so a tipped stone still curls under
        // gravity-aligned spin.
        private static void ApplySpinCurl(Puck stone, float dt)
        {
            var rb = stone.Rigidbody;
            Vector3 vel = rb.linearVelocity;
            vel.y = 0f;
            float speed = vel.magnitude;
            if (speed < MinPuckSpeedForCurl) return;

            float spinY = rb.angularVelocity.y;
            if (spinY > MaxSpinForCurl)  spinY = MaxSpinForCurl;
            if (spinY < -MaxSpinForCurl) spinY = -MaxSpinForCurl;

            Vector3 forward = vel / speed;
            Vector3 lateral = new Vector3(forward.z, 0f, -forward.x);    // 90° right of forward
            float coeff   = SpinCurlCoefficient * SpinCurlDirection;
            Vector3 deltaV = lateral * (coeff * spinY * speed * dt);
            rb.linearVelocity = rb.linearVelocity + deltaV;
        }

        // Sweep: if ANY player's stick blade is in a forward cone of
        // the stone and the stick is moving above SweepMinStickSpeed,
        // nudge the stone forward AND laterally toward the stick's
        // off-axis offset (side-bias turn — sweep one side, stone
        // curls that way).  Caps:
        //   * Speed ceiling (SweepMaxStoneSpeed) — no acceleration
        //     above terminal velocity.
        //   * Cumulative per-stone budget (SweepBudgetSec) — finite
        //     total effect, can't be sustained forever.
        //   * First qualifying stick wins (no stacking across multi-
        //     player sweepers).
        private static void ApplySweep(Puck stone, PuckExtras extras, float dt)
        {
            var rb = stone.Rigidbody;
            Vector3 vel = rb.linearVelocity;
            vel.y = 0f;
            float speed = vel.magnitude;
            if (speed < MinPuckSpeedForSweep) return;
            // Hard terminal-speed cap.  Without this, parking a stick
            // in the sweep cone would let the stone accelerate every
            // frame indefinitely — the "puck going forever" bug.
            // Real curling friction-reduction self-limits because
            // friction can't go negative; we have to enforce the
            // ceiling explicitly since we apply a constant boost.
            if (speed > SweepMaxStoneSpeed) return;
            // Per-stone cumulative budget.  The speed cap above only
            // prevents acceleration ABOVE the cap — at exactly the cap
            // sweep can still maintain the stone indefinitely.  The
            // budget makes the effect finite no matter what the drag
            // is, so eventually the stone decelerates naturally.
            if (extras == null || extras.CurlingSweepTimeUsed >= SweepBudgetSec) return;
            Vector3 forward = vel / speed;
            Vector3 stonePos = rb.position;

            var pm = GameApi.Players;
            if (pm == null) return;

            float bestCos = Mathf.Cos(SweepConeAngleDeg * Mathf.Deg2Rad);
            float sqRadius = SweepConeRadius * SweepConeRadius;

            // Real-curling rule: a sweeper from the OPPOSING team can
            // only brush the stone once it has passed the tee line
            // (the house centre, viewed from the thrower's stand).
            // Teammates of the thrower — including the thrower
            // themselves — can sweep anywhere along the trajectory.
            // _stoneThrower tracks owner; the thrower's stand is the
            // origin of the throw direction, and the house centre
            // marks the tee.
            ulong throwerId = 0;
            bool haveThrower = _stoneThrower.TryGetValue(stone, out throwerId);
            bool pastTee = haveThrower && IsStonePastTee(stonePos, throwerId);

            foreach (var pl in pm.GetPlayers())
            {
                if (pl == null || pl.Stick == null) continue;
                // Only the round's participants may sweep.  Sweep is a
                // direct per-frame velocity nudge — it bypasses the
                // collision system entirely (unlike a body/stick TOUCH,
                // which PuckPlayerCollisionLock blocks once a stone leaves
                // the queue), so without this gate ANY bystander on the
                // rink could brush a released stone and skew the throw.
                // The team/past-tee rules below further restrict WHICH
                // participant may sweep WHEN.
                if (!IsParticipant(pl.OwnerClientId)) continue;
                var stickRb = pl.Stick.Rigidbody;
                if (stickRb == null) continue;
                // Sample the BLADE point velocity relative to the body —
                // that's the sweep GESTURE, not the player's skating.
                // stickRb.linearVelocity returns the rigidbody centre
                // (the shaft handle near the grip), which:
                //   * barely moves during a real swing (the handle is the
                //     pivot — the blade tip is what swings), so genuine
                //     sweeps fail the gate, AND
                //   * tracks the player's skating speed when the stick is
                //     held still, so just skating past the stone trips
                //     the gate without any sweep gesture at all.
                // GetPointVelocity at BladeHandlePosition minus body
                // velocity isolates the swing — same pattern as the
                // shot-speed sampler in PlayerConfigPatches.cs.
                Vector3 bladeTipVel = stickRb.GetPointVelocity(pl.Stick.BladeHandlePosition);
                Vector3 bodyVel = (pl.PlayerBody != null && pl.PlayerBody.Rigidbody != null)
                                  ? pl.PlayerBody.Rigidbody.linearVelocity
                                  : Vector3.zero;
                if ((bladeTipVel - bodyVel).magnitude < SweepMinStickSpeed) continue;

                // Opposing-team gate.  If we know who threw the stone
                // and the sweeper isn't on their side, the stone must
                // have crossed the tee before the sweep counts.
                if (haveThrower && !pastTee
                    && !IsSweeperOnThrowerTeam(throwerId, pl.OwnerClientId))
                    continue;

                Vector3 bladePos = pl.Stick.BladeHandlePosition;
                Vector3 toBlade = bladePos - stonePos;
                toBlade.y = 0f;
                if (toBlade.sqrMagnitude > sqRadius) continue;
                if (toBlade.sqrMagnitude < 1e-4f) continue;
                Vector3 toBladeUnit = toBlade.normalized;
                float cos = Vector3.Dot(forward, toBladeUnit);
                if (cos < bestCos) continue;

                // Apply once, cap-style — first qualifying stick wins.
                // Consume from the per-stone budget so total sweep
                // effect is bounded; over a multi-frame sweep window
                // the budget drains until it hits SweepBudgetSec, then
                // future calls early-out above.
                rb.linearVelocity = rb.linearVelocity + forward * (SweepForwardBoost * dt);

                // Sweep-side turn — push the stone laterally in the
                // direction of the stick's offset from the puck's
                // forward axis.  Stick on the right side ⇒ stone
                // curls right; stick directly in front ⇒ no turn.
                // Magnitude scales with how far off-axis the stick
                // is (saturating at the cone radius), so straight-on
                // sweeping reads as pure speed boost and an offset
                // sweep reads as a deliberate turn.
                Vector3 rightVec = new Vector3(forward.z, 0f, -forward.x);
                float lateralOffset = Vector3.Dot(toBlade, rightVec);
                float lateralRatio  = Mathf.Clamp(lateralOffset / SweepConeRadius, -1f, 1f);
                rb.linearVelocity   = rb.linearVelocity
                                      + rightVec * (lateralRatio * SweepTurnCoefficient * SweepTurnDirection * dt);

                extras.CurlingSweepTimeUsed += dt;

                // Diagnostic: throttled per-stone log so we can
                // verify sweep is actually firing in playtest
                // without spamming every physics frame.  Logs at
                // most twice per second per stone — enough to see
                // a successful sweep window without flooding.
                if (!_lastSweepLogAbs.TryGetValue(stone, out float lastLog)
                    || Time.time - lastLog > 0.5f)
                {
                    _lastSweepLogAbs[stone] = Time.time;
                    float gestureSpeed = (bladeTipVel - bodyVel).magnitude;
                    string side = lateralRatio > 0.05f ? "RIGHT"
                                : lateralRatio < -0.05f ? "LEFT"
                                : "CENTRE";
                    Debug.Log("[OWP] CurlingDuel sweep — applied; "
                              + "stoneSpeed=" + speed.ToString("0.00")
                              + " budget=" + extras.CurlingSweepTimeUsed.ToString("0.00")
                              + "/" + SweepBudgetSec
                              + " sweeperId=" + pl.OwnerClientId
                              + " gestureSpeed=" + gestureSpeed.ToString("0.00")
                              + " bladeSide=" + side
                              + " lateralRatio=" + lateralRatio.ToString("+0.00;-0.00")
                              + " (turnCoef=" + SweepTurnCoefficient + ")");
                }
                return;
            }
        }

        // Per-stone last-log timestamp for the ApplySweep diagnostic.
        // Throttles the success log to ~2 Hz per stone so a 3-second
        // sweep window produces ~6 lines instead of ~180.  Cleared
        // alongside _stoneThrower / _roundPucks in FinalizeDuel.
        private static readonly Dictionary<Puck, float> _lastSweepLogAbs
            = new Dictionary<Puck, float>();

        /// <summary>
        /// True if <paramref name="stonePos"/> has crossed the tee
        /// (the house centre) measured along the throw axis from the
        /// thrower's stand.  We project (stonePos − houseCenter) onto
        /// the unit (houseCenter − standPos) vector — positive means
        /// the stone is past the house from the thrower's perspective.
        /// Degenerate stand → house vector (stand exactly on the
        /// button) returns true so the rule fails-open rather than
        /// locking the stone forever.
        /// </summary>
        private static bool IsStonePastTee(Vector3 stonePos, ulong throwerId)
        {
            Vector3 standPos = ResolveStandPos(throwerId);
            Vector3 housePos = ActivityTeleports.CurlingHouseCenter;
            Vector3 throwDir = housePos - standPos;
            throwDir.y = 0f;
            if (throwDir.sqrMagnitude < 1e-4f) return true;
            throwDir.Normalize();
            Vector3 fromTee = stonePos - housePos;
            fromTee.y = 0f;
            return Vector3.Dot(fromTee, throwDir) > 0f;
        }

        /// <summary>
        /// True if the sweeper counts as a teammate of the thrower for
        /// the defensive-sweep gate (opposing-team sweepers can only
        /// brush a stone after it passes the tee).  Cases:
        ///   * Same player                — always a teammate of self.
        ///   * Teams format               — pairs by curling-internal
        ///                                  entry.Team (derived from
        ///                                  vanilla PlayerTeam when set).
        ///   * Solo / Duel / FFA          — no formal teams exist, so
        ///                                  everyone counts as a
        ///                                  teammate.  Without this,
        ///                                  the past-tee gate blocks
        ///                                  every non-thrower from
        ///                                  sweeping; in practice the
        ///                                  thrower is parked at the
        ///                                  stand mid-throw, so the
        ///                                  net result was "nobody can
        ///                                  sweep before the house".
        /// </summary>
        private static bool IsSweeperOnThrowerTeam(ulong throwerId, ulong sweeperId)
        {
            if (throwerId == sweeperId) return true;
            if (_format != Format.Teams) return true;
            if (!_players.TryGetValue(throwerId, out var t)) return false;
            if (!_players.TryGetValue(sweeperId, out var s)) return false;
            return t.Team == s.Team;
        }

        // ── Internals: end-of-round scoring ─────────────────────────────

        private static void EndRound()
        {
            float now = Time.time;
            ComputeScoresIntoEntries(out int teamAPoints, out int teamBPoints, out string topLabel);

            // Bank this round's points into the running totals.  ComputeScores
            // already filled LastEndScore for the round just played.
            foreach (var e in _players.Values)
                e.CumulativeScore += e.LastEndScore;

            // One-liner describing what THIS round scored — drives both the
            // chat note and the RoundBreak HUD banner.
            _lastRoundResultText = BuildRoundResultText(teamAPoints, teamBPoints);

            bool finalRound = _roundNumber >= _totalRounds;

            if (!finalRound)
            {
                // Multi-round formats (FFA / Teams): announce the round
                // result, then linger on the scored sheet so players see
                // where rocks landed before it's swept clear for the next
                // round (StartNextRound, fired from the RoundBreak tick).
                Announce("Round " + _roundNumber + "/" + _totalRounds + ": " + _lastRoundResultText);
                _state               = GlobalState.RoundBreak;
                _resultsEndAbs       = now + RoundBreakSec;
                _nextHudBroadcastAbs = 0f;
                return;
            }

            // Final round (or single-end Solo/Duel) — full results, then
            // the standard Ending linger before teardown.
            AnnounceFinalResults();
            _state               = GlobalState.Ending;
            _resultsEndAbs       = now + ResultsLingerSec;
            _nextHudBroadcastAbs = 0f;
        }

        /// <summary>
        /// Sweep the sheet and kick off the next round: despawn every stone
        /// from the round just scored, reset each participant's per-round
        /// rock count, restart the throw rotation, and spawn the first
        /// thrower's stone.  Fired from the RoundBreak tick once the result
        /// linger elapses.  Only reached by multi-round formats.
        /// </summary>
        private static void StartNextRound()
        {
            CleanupRoundPucks();          // despawns + clears the per-stone maps
            _lastSweepLogAbs.Clear();
            try { PuckPlayerCollisionLock.ClearForKind(LobbyKind.CurlingDuel); } catch { }

            _roundNumber++;
            foreach (var e in _players.Values)
            {
                e.RoundThrowsRemaining = _rocksPerRound;
                e.LastEndScore         = 0;
            }

            _throwOrderIdx             = 0;
            _activeStone               = null;
            _activeStoneSettleStartAbs = 0f;
            _activeStoneSpawnedAtAbs   = 0f;
            _lastShotInfo              = null;
            _lastShotInfoUntilAbs      = 0f;
            _advanceQueued             = false;
            _advanceFellOff            = false;
            _outOfAreaCancelAtAbs      = 0f;
            _settleTimeoutAbs          = 0f;
            _state                     = GlobalState.Running;

            Announce("── Round " + _roundNumber + "/" + _totalRounds + " ──");
            SpawnStoneForActiveThrower();
            _nextHudBroadcastAbs = 0f;
        }

        // Plain-text summary of the round just scored (the HUD wraps it in
        // colour).  Teams → "BLUE +2" / "RED +1" / "BLANK END"; FFA / Duel →
        // the top scorer's "Name +X" (or "BLANK END" if nobody scored).
        private static string BuildRoundResultText(int teamAPoints, int teamBPoints)
        {
            if (_format == Format.Teams)
            {
                if (teamAPoints == teamBPoints) return "BLANK END";
                return teamAPoints > teamBPoints
                    ? "BLUE +" + teamAPoints
                    : "RED +"  + teamBPoints;
            }
            Entry top = null;
            foreach (var e in _players.Values)
                if (e.LastEndScore > 0 && (top == null || e.LastEndScore > top.LastEndScore)) top = e;
            return top == null ? "BLANK END" : top.Name + " +" + top.LastEndScore;
        }

        /// <summary>
        /// Game-over announcement (called once, after the final round).
        /// Solo → in-house tally; Teams → cumulative blue-vs-red totals;
        /// FFA / Duel → a ranked standings list.
        /// </summary>
        private static void AnnounceFinalResults()
        {
            if (_format == Format.Solo)
            {
                int inHouse = 0;
                float bestDist = float.MaxValue;
                foreach (var puck in _roundPucks)
                {
                    if (puck == null || puck.Rigidbody == null) continue;
                    var extras = puck.GetComponent<PuckExtras>();
                    if (extras != null && extras.Invalid) continue;
                    float d = XZDistanceToHouseCenter(puck.Rigidbody.position);
                    if (d <= HouseRadius)
                    {
                        inHouse++;
                        if (d < bestDist) bestDist = d;
                    }
                }
                string bestStr = inHouse > 0 ? bestDist.ToString("0.0") + "m" : "—";
                Announce("Curling practice complete. In house: " + inHouse + "/" + ThrowsPerPlayer
                         + " · best: " + bestStr);
            }
            else if (_format == Format.Teams)
            {
                GetTeamTotals(out int blue, out int red);
                if (blue == red)
                    Announce("Curling FINAL: TIE " + blue + "–" + red + ".");
                else
                    Announce("Curling FINAL: " + (blue > red ? "BLUE" : "RED") + " wins "
                             + Mathf.Max(blue, red) + "–" + Mathf.Min(blue, red) + ".");

                if (_curlingMmrEligible && _players.Count == 4)
                {
                    var placements = new List<ulong[]>();
                    if (blue == red)
                    {
                        var all = new List<ulong>(_players.Keys);
                        placements.Add(all.ToArray());
                    }
                    else
                    {
                        int winningTeam = blue > red ? 0 : 1;
                        var winners = new List<ulong>(2);
                        var losers  = new List<ulong>(2);
                        foreach (var e in _players.Values)
                            (e.Team == winningTeam ? winners : losers).Add(e.ClientId);
                        placements.Add(winners.ToArray());
                        placements.Add(losers.ToArray());
                    }
                    foreach (string line in PlayerRecords.ApplyMmrPlacements(MmrCategory.Curling, placements))
                        Announce(line);
                }
            }
            else
            {
                // FFA / Duel — ranked by cumulative score.
                Announce("─── Curling Results ───");
                var sorted = new List<Entry>(_players.Values);
                sorted.Sort((a, b) => b.CumulativeScore.CompareTo(a.CumulativeScore));
                for (int i = 0; i < sorted.Count; i++)
                    Announce((i + 1) + ". " + sorted[i].Name + ": " + sorted[i].CumulativeScore);
            }
        }

        // Sum cumulative points per side for the Teams format (Team 0 = Blue,
        // Team 1 = Red).
        private static void GetTeamTotals(out int blue, out int red)
        {
            blue = 0; red = 0;
            foreach (var e in _players.Values)
            {
                if (e.Team == 0) blue += e.CumulativeScore;
                else             red  += e.CumulativeScore;
            }
        }

        // Apply real-curling scoring against _roundPucks.  Closest team
        // scores 1 per stone closer than ANY opponent's closest.  Solo
        // returns zero "scores" since there's no opponent.
        private static void ComputeScoresIntoEntries(out int teamAPoints, out int teamBPoints, out string winnerLabel)
        {
            teamAPoints = 0; teamBPoints = 0; winnerLabel = null;
            foreach (var e in _players.Values) e.LastEndScore = 0;

            if (_format == Format.Solo) return;

            // Build per-side / per-player closest distances + per-stone
            // distances.  For Teams we group by Entry.Team; for FFA / Duel
            // each player is their own side.  Owner lookup goes through
            // _stoneThrower because curling stones bypass the standard
            // PerPlayerConfigManager registry — TryGetPuckOwner would
            // always fail and we'd skip every stone.
            var stoneScores = new List<(ulong ownerId, int side, float dist)>();
            foreach (var puck in _roundPucks)
            {
                if (puck == null || puck.Rigidbody == null) continue;
                var extras = puck.GetComponent<PuckExtras>();
                if (extras != null && extras.Invalid) continue;
                // Only stones that were actually released score; an
                // unreleased stone could only be here via a disconnect
                // mid-throw, but it doesn't deserve to score either way.
                if (extras == null || !extras.Released) continue;
                if (!_stoneThrower.TryGetValue(puck, out var ownerId)) continue;
                if (!_players.TryGetValue(ownerId, out var owner)) continue;
                float d = XZDistanceToHouseCenter(puck.Rigidbody.position);
                if (d > HouseRadius) continue;
                int side = (_format == Format.Teams) ? owner.Team : (int)ownerId;
                stoneScores.Add((ownerId, side, d));
            }

            if (stoneScores.Count == 0)
            {
                winnerLabel = "BLANK END (no stones in house)";
                return;
            }

            // Sort ascending by dist; iterate while every stone belongs
            // to the same side AND no opposing stone ties within epsilon.
            stoneScores.Sort((a, b) => a.dist.CompareTo(b.dist));
            int winningSide = stoneScores[0].side;
            int points = 0;
            for (int i = 0; i < stoneScores.Count; i++)
            {
                if (stoneScores[i].side != winningSide) break;
                // Tie check against the next opposing stone.  If the
                // next opposing stone is within epsilon of the previous
                // winning stone, it's a blank end.
                if (i + 1 < stoneScores.Count
                    && stoneScores[i + 1].side != winningSide
                    && stoneScores[i + 1].dist - stoneScores[i].dist < ScoringEpsilon)
                {
                    return;     // blank — leaves both sides at 0
                }
                points++;
                // Per-owner credit
                ulong ownerId = stoneScores[i].ownerId;
                if (_players.TryGetValue(ownerId, out var owner)) owner.LastEndScore++;
            }

            if (_format == Format.Teams)
            {
                if (winningSide == 0) { teamAPoints = points; winnerLabel = "TEAM A"; }
                else                  { teamBPoints = points; winnerLabel = "TEAM B"; }
            }
        }

        private static float XZDistanceToHouseCenter(Vector3 pos)
        {
            Vector3 c = ActivityTeleports.CurlingHouseCenter;
            float dx = pos.x - c.x;
            float dz = pos.z - c.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>
        /// Pure-read "if the end stopped now" projection — mirrors
        /// <see cref="ComputeScoresIntoEntries"/>'s closest-rock rule
        /// but doesn't touch Entry.LastEndScore (so the real
        /// end-of-round compute isn't polluted).  Returns a HUD-
        /// ready coloured segment or null when there's nothing to
        /// project (solo / no stones in house).  Re-evaluated on
        /// every BuildPhase call so takeouts that change the
        /// standing reflect immediately on the multi-mode HUD.
        /// </summary>
        private static string BuildProjectionLine()
        {
            if (_format == Format.Solo) return null;

            // Collect every live, in-house stone with its owner +
            // side.  Mirrors the gather loop in
            // ComputeScoresIntoEntries verbatim.
            var stoneScores = new List<(ulong ownerId, int side, float dist)>();
            foreach (var puck in _roundPucks)
            {
                if (puck == null || puck.Rigidbody == null) continue;
                var extras = puck.GetComponent<PuckExtras>();
                if (extras == null || extras.Invalid || !extras.Released) continue;
                if (!_stoneThrower.TryGetValue(puck, out var ownerId)) continue;
                if (!_players.TryGetValue(ownerId, out var owner)) continue;
                float d = XZDistanceToHouseCenter(puck.Rigidbody.position);
                if (d > HouseRadius) continue;
                int side = (_format == Format.Teams) ? owner.Team : (int)ownerId;
                stoneScores.Add((ownerId, side, d));
            }

            if (stoneScores.Count == 0) return null;

            stoneScores.Sort((a, b) => a.dist.CompareTo(b.dist));
            int winningSide = stoneScores[0].side;
            int winningPoints = 0;
            ulong winnerOwnerForDuel = stoneScores[0].ownerId;
            for (int i = 0; i < stoneScores.Count; i++)
            {
                if (stoneScores[i].side != winningSide) break;
                // Blank-end tiebreak — same epsilon as real compute.
                if (i + 1 < stoneScores.Count
                    && stoneScores[i + 1].side != winningSide
                    && stoneScores[i + 1].dist - stoneScores[i].dist < ScoringEpsilon)
                {
                    return "<color=#FFD43B>Projected: BLANK END</color>";
                }
                winningPoints++;
            }

            if (winningPoints == 0) return null;

            if (_format == Format.Teams)
            {
                string label = winningSide == 0 ? "Blue" : "Red";
                return "<color=#33FF66>Projected: " + label + " +" + winningPoints + "</color>";
            }

            // Duel / FFA: name the leading player.
            if (_players.TryGetValue(winnerOwnerForDuel, out var winner))
            {
                return "<color=#33FF66>Projected: " + winner.Name + " +" + winningPoints + "</color>";
            }
            return null;
        }

        // ── Internals: teardown ─────────────────────────────────────────

        private static void FinalizeDuel()
        {
            if (_state == GlobalState.Idle) return;

            // Natural completion → report to Pucklympics (cancels skip this).
            if (_state == GlobalState.Ending)
            {
                foreach (var e in _players.Values)
                    Pucklympics.RecordEventResult(LobbyKind.CurlingDuel, e.ClientId, e.CumulativeScore);
            }

            // Cleanup all stones spawned this round.  Skip nulls /
            // !IsSpawned — other systems can destroy them mid-round.
            CleanupRoundPucks();

            // (Snapshot restore loop removed — no preset mutation
            // happens at Start anymore, so there's nothing to restore.
            // _snapshotPreset / _snapshotCustom are always empty.)

            foreach (var entry in _players.Values)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(entry.ClientId, false, null, 0f); }
                catch { }
            }

            try { OpenWorldNetworkSync.SetActivityActive(LobbyKind.CurlingDuel, false); } catch { }
            try { ActivityLobby.OnActivityEnded(LobbyKind.CurlingDuel); } catch { }

            PerPlayerConfigManager.ClearSpawnBlockFor(LobbyKind.CurlingDuel);
            // Clear activity-kind marks on any lingering curling
            // stones (the round despawn will destroy them in the
            // next instant anyway, but defensive in case Finalize
            // races a re-Open).
            PuckPlayerCollisionLock.ClearForKind(LobbyKind.CurlingDuel);

            // Vanilla team reassignment (4p Teams) is intentionally NOT
            // reverted — the team flip persists past the round.

            // Snapshot the participant list BEFORE clearing _players —
            // we still need their client ids for the puck re-spawn
            // below, but we must clear _players FIRST so the
            // IsParticipant check inside EnsurePuckFor returns false
            // and doesn't re-mark the fresh puck for CurlingDuel
            // (which would trip the collision-lock Tick the moment
            // the puck rolled past the queue volume, leaving the
            // post-round puck body-untouchable).
            var participantIds = new List<ulong>(_players.Count);
            foreach (var entry in _players.Values) participantIds.Add(entry.ClientId);
            _players.Clear();
            _curlingMmrEligible = false;

            // Restore each participant's normal puck — we cleared it
            // out on Start so curling stones were the only pucks in
            // play, and the standard per-player auto-spawn path only
            // fires on body respawn (which doesn't happen between
            // round end and continued open-world play).  EnsurePuckFor
            // is idempotent so a player who reconnected mid-round and
            // got a fresh puck via OnPlayerBodySpawned is unaffected.
            var pm = GameApi.Players;
            if (pm != null)
            {
                foreach (var id in participantIds)
                {
                    var p = pm.GetPlayerByClientId(id);
                    if (p == null || p.PlayerBody == null) continue;
                    try { PerPlayerConfigManager.EnsurePuckFor(p); }
                    catch (System.Exception ex)
                    { Debug.LogWarning("[OWP] CurlingDuel re-spawn puck failed: " + ex.Message); }
                }
            }
            _throwOrder.Clear();
            _memberOrder.Clear();
            _throwOrderIdx             = 0;
            _activeStone               = null;
            _activeStoneSettleStartAbs = 0f;
            _activeStoneSpawnedAtAbs   = 0f;
            _state                     = GlobalState.Idle;
            _format                    = Format.Solo;
            _roundPucks.Clear();
            _stoneThrower.Clear();
            _stoneRestStartAbs.Clear();
            _stoneLabelText.Clear();
            _lastSweepLogAbs.Clear();
            _settleTimeoutAbs          = 0f;
            _resultsEndAbs             = 0f;
            _outOfAreaCancelAtAbs      = 0f;
            _nextHudBroadcastAbs       = 0f;
            _lastShotInfo              = null;
            _lastShotInfoUntilAbs      = 0f;
            _advanceQueued             = false;
            _advanceFellOff            = false;
            _rocksPerRound             = ThrowsPerPlayer;
            _totalRounds               = 1;
            _roundNumber               = 1;
            _lastRoundResultText       = null;
        }

        private static void CleanupRoundPucks()
        {
            for (int i = 0; i < _roundPucks.Count; i++)
            {
                var p = _roundPucks[i];
                if (p == null) continue;
                try { TryDespawnPuck(p); }
                catch (System.Exception ex)
                { Debug.LogWarning("[OWP] CurlingDuel cleanup despawn failed: " + ex.Message); }
            }
            _roundPucks.Clear();
            _stoneThrower.Clear();
            _stoneRestStartAbs.Clear();
            _stoneLabelText.Clear();
        }

        // Mirrors PerPlayerConfigManager.TryDespawn — we don't have
        // access to the private helper, so duplicate the small two-step
        // path here.  PuckManager → Server_DespawnPuck with a
        // NetworkObject.Despawn fallback for the path where the
        // PuckManager singleton has already been torn down.
        private static void TryDespawnPuck(Puck puck)
        {
            try
            {
                var pm = GameApi.Find<PuckManager>();
                if (pm != null) { GameApi.DespawnPuck(puck); return; }
            }
            catch { }
            try
            {
                var no = puck != null ? puck.GetComponent<Unity.Netcode.NetworkObject>() : null;
                if (no != null && no.IsSpawned) no.Despawn(true);
            }
            catch { }
        }

        // ── Internals: turn order, scales, area check, HUD ──────────────

        private static void BuildThrowOrder()
        {
            _throwOrder.Clear();
            // Stones-per-player × thrower-id sequence in the
            // mode-specific order, then iterate by index in the round
            // loop using ThrowsRemaining as the gate.
            //
            // 4 players → 2v2 team-alternating A1 B1 A2 B2 A1 B1 …
            // 3 players → FFA round-robin A B C
            // 2 players → 1v1 alternating A B
            // 1 player → solo: just A
            //
            // We only store one rotation cycle.  TickThrowFlow walks
            // _throwOrderIdx modulo Count, gated by ThrowsRemaining.
            // Build the per-team sub-lists in stable member-join order
            // (NOT Dictionary enumeration, which is undocumented-stable
            // on .NET Framework — see _memberOrder).
            var byTeam = new List<List<ulong>> { new List<ulong>(), new List<ulong>() };
            for (int i = 0; i < _memberOrder.Count; i++)
            {
                if (_players.TryGetValue(_memberOrder[i], out var e))
                    byTeam[e.Team].Add(e.ClientId);
            }

            if (_format == Format.Teams)
            {
                int maxLen = Mathf.Max(byTeam[0].Count, byTeam[1].Count);
                for (int i = 0; i < maxLen; i++)
                {
                    if (i < byTeam[0].Count) _throwOrder.Add(byTeam[0][i]);
                    if (i < byTeam[1].Count) _throwOrder.Add(byTeam[1][i]);
                }
            }
            else
            {
                for (int i = 0; i < _memberOrder.Count; i++)
                    _throwOrder.Add(_memberOrder[i]);
            }
        }

        // (SnapshotAndForceScales / RestoreSnapshotFor removed.  The
        // previous implementation switched every participant to a
        // Custom preset so newly-spawned per-player pucks would inherit
        // ForcedPuckScale + ForcedPuckMass, but had a Vanilla-preset
        // bug where ConfigPresets.Get(Vanilla) returns null and the
        // resulting forced bundle zeroed every other field — destroying
        // the participant's body movement, stick mass, and ground
        // hover for the duration of the round.  Stone properties are
        // written directly in SpawnNextStone, so the preset switch was
        // redundant anyway.)

        private static bool AllParticipantsOutOfArea()
        {
            var pm = GameApi.Players;
            if (pm == null) return false;
            int resolvable = 0;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                if (IsPositionInPlayArea(p.PlayerBody.transform.position)) return false;
            }
            return resolvable > 0;
        }

        /// <summary>
        /// True when <paramref name="pos"/> is within
        /// <see cref="OutOfAreaDistance"/> of the sheet midpoint
        /// (stand centroid ↔ house) on the XZ plane.  Single source of
        /// truth shared by the all-participants auto-cancel above and the
        /// client-side leave-game prompt — the wide 25 m envelope means
        /// following / sweeping a stone toward the house never counts as
        /// leaving, only skating clear off the sheet does.
        /// </summary>
        public static bool IsPositionInPlayArea(Vector3 pos)
        {
            Vector3 mid = (StandCentroid + ActivityTeleports.CurlingHouseCenter) * 0.5f;
            float dx = pos.x - mid.x;
            float dz = pos.z - mid.z;
            return dx * dx + dz * dz <= OutOfAreaDistance * OutOfAreaDistance;
        }

        // Tint every renderer on <paramref name="puck"/> to
        // <paramref name="color"/>.  Used on spawn to mark the stone's
        // team — Team A = blue, Team B = red.  We don't bother
        // snapshotting the prefab colour for a future restore branch
        // because curling stones are always despawned at end of round
        // (invalidation despawns immediately; cleanup despawns the
        // rest), so no live stone ever needs the original colour back.
        // Vanilla team palette for curling stones — Blue / Red mirror
        // the vanilla scoreboard colour scheme so a player's stone
        // matches the team jersey their friends see them in.  Team-
        // None / unresolved (spectator, mid-PositionSelect) returns a
        // neutral grey so the stone is still legible against the ice.
        private static readonly Color StoneColorBlue    = new Color(0.30f, 0.55f, 1.00f, 1f);
        private static readonly Color StoneColorRed     = new Color(1.00f, 0.30f, 0.30f, 1f);
        private static readonly Color StoneColorNeutral = new Color(0.80f, 0.80f, 0.85f, 1f);

        // 1 = blue side, 2 = red side, 0 = neutral (spectator / team-None /
        // unresolved).  Single source of truth for BOTH the stone tint and
        // the custom stone skin so the two can never disagree.
        //
        // In Teams/Duel formats the round runs as a deterministic split (first
        // two joiners → curling Team 0 / blue, next two → Team 1 / red — see
        // the Entry-build loop in Start).  Use that curling-internal
        // assignment so the on-sheet visual always splits blue / red
        // regardless of which vanilla hockey teams the players happen to be on
        // (reading p.Team could yield lopsided splits if hockey teams didn't
        // line up with the curling pairing).  Other formats fall back to the
        // vanilla PlayerTeam so a Blue-team player still throws blue stones.
        private static int ResolveStoneSideForThrower(ulong clientId)
        {
            try
            {
                if ((_format == Format.Teams || _format == Format.Duel)
                    && _players.TryGetValue(clientId, out var entry))
                {
                    // Head-to-head formats use the curling-internal team (which
                    // the vanilla jersey was reassigned to match) so the side
                    // is deterministic and independent of NetworkVariable
                    // replication timing on the team flip.
                    return entry.Team == 0 ? 1 : 2;
                }
                var pm = GameApi.Players;
                var p  = pm != null ? pm.GetPlayerByClientId(clientId) : null;
                if (p == null) return 0;
                switch (p.Team)
                {
                    case PlayerTeam.Blue: return 1;
                    case PlayerTeam.Red:  return 2;
                    default:              return 0;
                }
            }
            catch { return 0; }
        }

        private static Color ResolveStoneColorForThrower(ulong clientId)
        {
            switch (ResolveStoneSideForThrower(clientId))
            {
                case 1:  return StoneColorBlue;
                case 2:  return StoneColorRed;
                default: return StoneColorNeutral;
            }
        }

        private static void TintColor(Puck puck, Color color)
        {
            if (puck == null) return;
            var renderers = puck.GetComponentsInChildren<Renderer>(true);
            if (renderers == null || renderers.Length == 0) return;
            foreach (var r in renderers)
            {
                if (r == null || r.material == null) continue;
                try { r.material.color = color; } catch { }
            }
        }

        // ── HUD broadcast ───────────────────────────────────────────────

        private static void BroadcastHudThrottled(float now)
        {
            if (now < _nextHudBroadcastAbs) return;
            _nextHudBroadcastAbs = now + HudBroadcastInterval;
            BroadcastHud(now);
        }

        private static void BroadcastHud(float now)
        {
            string timeText = BuildTimeText(now);
            // 0xFF "none" during the results linger so the leave-game
            // prompt doesn't pop over the FINAL banner — the round
            // auto-finalises on its own.  Stays Curling through Settling
            // (the round isn't scored yet, so leaving is still valid).
            byte hudKind = _state == GlobalState.Ending
                ? (byte)0xFF : (byte)LobbyKind.CurlingDuel;
            foreach (var entry in _players.Values)
            {
                string phase = BuildPhase(entry, now);
                try { OpenWorldNetworkSync.SendScoreActivityToClient(entry.ClientId, phase, timeText, hudKind); }
                catch { }
            }
        }

        private static string BuildTimeText(float now)
        {
            switch (_state)
            {
                case GlobalState.Running:
                    if (_throwOrder.Count > 0
                        && _players.TryGetValue(_throwOrder[_throwOrderIdx], out var active))
                    {
                        // Multi-round formats count rounds; single-end
                        // formats (Solo / Duel) count throws as before.
                        if (_totalRounds > 1)
                            return "Round " + _roundNumber + "/" + _totalRounds;
                        int n = ThrowsPerPlayer - active.ThrowsRemaining;
                        if (n <= 0) n = 1;
                        return "Throw " + n + "/" + ThrowsPerPlayer;
                    }
                    return "—";
                case GlobalState.Settling:
                    return "SETTLING";
                case GlobalState.RoundBreak:
                    return "ROUND " + _roundNumber + "/" + _totalRounds;
                case GlobalState.Ending:
                    // "FINAL · Xs" matches the darts + skeeball ending
                    // label so the post-round HUD looks the same shape
                    // across every minigame.  The countdown ticks down
                    // to the round teardown so players know when the
                    // results screen clears.
                    int secs = Mathf.CeilToInt(Mathf.Max(0f, _resultsEndAbs - now));
                    return "FINAL · " + secs + "s";
                default:
                    return "—";
            }
        }

        private static string BuildPhase(Entry self, float now)
        {
            // Out-of-area warning eats every other phase line — players
            // need to know the round is about to forfeit.
            if (_outOfAreaCancelAtAbs > 0f
                && (_state == GlobalState.Running || _state == GlobalState.Settling))
            {
                int secs = Mathf.CeilToInt(_outOfAreaCancelAtAbs - now);
                if (secs < 0) secs = 0;
                return "<color=#FF5252>RETURN TO AREA · " + secs + "s</color>";
            }

            // Fell-off-the-sheet flash for this viewer (checked before the
            // invalid-touch flash so a fall-off reports the right reason).
            if (now < self.FellOffFlashUntilAbs)
                return "<color=#FF5252>STONE OFF THE SHEET — throw lost</color>";

            // Invalid-touch flash for this viewer.
            if (now < self.InvalidFlashUntilAbs)
                return "<color=#FF5252>INVALID — touched after release</color>";

            string others = JoinOtherScores(self);
            string scoreTrail = string.IsNullOrEmpty(others) ? "" : " · " + others;

            if (_state == GlobalState.RoundBreak)
            {
                // Between-round banner: what this round scored + running
                // totals, while the scored sheet lingers on screen.
                string res = string.IsNullOrEmpty(_lastRoundResultText) ? "" : " · " + _lastRoundResultText;
                return "<color=#33FF66>ROUND " + _roundNumber + "/" + _totalRounds + res + "</color>" + scoreTrail;
            }

            if (_state == GlobalState.Ending)
            {
                // Game-over verdict line — based on CUMULATIVE totals across
                // all rounds (not the final round alone).
                if (_format == Format.Solo)
                    return "<color=#33FF66>PRACTICE COMPLETE</color>";

                if (_format == Format.Teams)
                {
                    GetTeamTotals(out int blue, out int red);
                    int mine   = self.Team == 0 ? blue : red;
                    int theirs = self.Team == 0 ? red  : blue;
                    if (mine >  theirs) return "<color=#33FF66>WIN!</color>"  + scoreTrail;
                    if (mine == theirs) return "<color=#FFD43B>TIE</color>"   + scoreTrail;
                    return "<color=#FF5252>LOST</color>" + scoreTrail;
                }

                // FFA / Duel — highest cumulative wins.
                int top = 0;
                foreach (var e in _players.Values) if (e.CumulativeScore > top) top = e.CumulativeScore;
                if (top == 0)
                    return "<color=#FFD43B>NO POINTS</color>" + scoreTrail;
                if (self.CumulativeScore == top)
                    return "<color=#33FF66>WIN! " + self.CumulativeScore + "pt</color>" + scoreTrail;
                return "<color=#FF5252>LOST</color>" + scoreTrail;
            }

            if (_state == GlobalState.Settling)
                return "<color=#FFD43B>SETTLING…</color>" + scoreTrail;

            // Running — show the active thrower with their throw number.
            if (_throwOrder.Count == 0 || !_players.TryGetValue(_throwOrder[_throwOrderIdx], out var active))
                return "Curling" + scoreTrail;

            int n = ThrowsPerPlayer - active.ThrowsRemaining;
            if (n <= 0) n = 1;
            bool yourTurn = (active.ClientId == self.ClientId);

            // Solo branch — show a running "in house: X · best: Y.Ym"
            // tally instead of the multi-player "YOU 0pt" segment.
            // Plus the between-attempt info line, which the user
            // explicitly wanted (no idea if puck counted / how close).
            if (_format == Format.Solo)
            {
                ComputeSoloStats(out int inHouse, out int settled, out float bestDist);
                string stats = "In house: " + inHouse + "/" + settled
                             + (inHouse > 0 ? " · best " + bestDist.ToString("0.0") + "m" : "");
                string label = "<color=#33FF66>YOUR THROW · " + n + "/" + ThrowsPerPlayer + "</color>";
                string between = (now < _lastShotInfoUntilAbs && !string.IsNullOrEmpty(_lastShotInfo))
                    ? _lastShotInfo + " · "
                    : "";
                return between + label + " · " + stats;
            }

            // Multi-round formats label the turn by round; single-end
            // formats keep the throw counter.  Teams hides player names
            // entirely — the active side reads as BLUE / RED.
            string turnSuffix = _totalRounds > 1
                ? "Round " + _roundNumber + "/" + _totalRounds
                : (n + "/" + ThrowsPerPlayer);
            string activeWho = (_format == Format.Teams)
                ? (active.Team == 0 ? "BLUE" : "RED")
                : active.Name;
            string multiLabel = yourTurn
                ? "<color=#33FF66>YOUR THROW · " + turnSuffix + "</color>"
                : "<color=#FFD43B>" + activeWho + " throwing · " + turnSuffix + "</color>";
            // Between-attempt info on top of the standard turn label
            // so the previous shot's result is still visible while the
            // next throw is being set up.
            string betweenMulti = (now < _lastShotInfoUntilAbs && !string.IsNullOrEmpty(_lastShotInfo))
                ? _lastShotInfo + " · "
                : "";
            // Live "if the end stopped now" projection — recomputed
            // every HUD push so takeouts that change the standing
            // reflect immediately.
            string projection = BuildProjectionLine();
            string trail = string.IsNullOrEmpty(others) ? "" : " · " + others;
            if (!string.IsNullOrEmpty(projection)) trail += " · " + projection;
            return betweenMulti + multiLabel + trail;
        }

        // Walk every still-live stone in <see cref="_roundPucks"/> and
        // count which are inside the house + the best distance.  Used
        // by the solo HUD branch since solo doesn't have a cumulative
        // points column — the running stats answer "what have I
        // actually done so far".
        private static void ComputeSoloStats(out int inHouse, out int settled, out float bestDist)
        {
            inHouse = 0; settled = 0; bestDist = float.MaxValue;
            foreach (var puck in _roundPucks)
            {
                if (puck == null || puck.Rigidbody == null) continue;
                var extras = puck.GetComponent<PuckExtras>();
                if (extras == null || !extras.Released) continue;
                settled++;
                float d = XZDistanceToHouseCenter(puck.Rigidbody.position);
                if (d <= HouseRadius) inHouse++;
                if (d < bestDist) bestDist = d;
            }
            if (settled == 0) bestDist = 0f;
        }

        private static string JoinOtherScores(Entry viewer)
        {
            if (_players.Count <= 1) return "";
            // Teams (4p) hides individual names per request — the score
            // readout is the two side totals, summed across all rounds.
            if (_format == Format.Teams)
            {
                GetTeamTotals(out int blue, out int red);
                return "BLUE " + blue + "pt · RED " + red + "pt";
            }
            var parts = new List<string>(_players.Count);
            foreach (var e in _players.Values)
            {
                if (e == viewer)
                    parts.Add("YOU " + e.CumulativeScore + "pt");
                else
                    parts.Add(e.Name + " " + e.CumulativeScore + "pt");
            }
            return string.Join(" · ", parts);
        }

        // ── Chat helpers ────────────────────────────────────────────────

        private static void Feedback(ulong clientId, string msg)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            try { inst.SendOwpFeedbackPublic(msg, clientId); } catch { }
        }

        private static void Announce(string msg)
        {
            foreach (var entry in _players.Values) Feedback(entry.ClientId, msg);
        }

        private static string ResolveName(ulong clientId)
        {
            if (_players.TryGetValue(clientId, out var e)) return e.Name;
            var pm = GameApi.Players;
            var p = pm?.GetPlayerByClientId(clientId);
            if (p == null || p.Username == null) return "Player";
            return p.Username.ToString();
        }
    }
}
