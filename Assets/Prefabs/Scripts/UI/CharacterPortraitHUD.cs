using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// The driver's portrait, top-left: a box outlined in the local team's colour (red Team 1, blue Team 2,
/// black single-player) over a faded square of the same colour, with the selected car's character
/// animating on top and reacting to what the car is doing.
///
/// The character is NOT clipped to the box. The art is drawn around it, and some animations reach
/// outside on purpose, so the character draws on top of the outline and over anything nearby.
///
/// Which character shows comes from the <see cref="PortraitCharacter"/> assets in
/// <c>Resources/Portraits</c>: the one listing the selected car's name, else the one ticked Fallback.
///
/// What it shows is decided in TIERS. A higher tier always covers a lower one; within a tier, the newest
/// animation to start covers the others. So an animation is only ever cut by its own tier or one above.
///  3. ENVIRONMENTAL (things that happen to the player):
///     - LIMIT BREAK while the car is past the speed barrier: its transition once per break, then its loop.
///     - The BOULDER HIT sequence: Start once, Loop for as long as the camera holds still after the hit
///       (CameraFollow's Boulder Hit Hold), End once. Every hit starts it over.
///     - One-shot LIGHTNING HIT, DRONE HIT and MONEY GET.
///  2. INPUT (the player's own doing):
///     - DRIFTING HARD left/right, on the ground with the stick at (nearly) full lock: the transition once,
///       then the hold loop for as long as the stick stays over.
///     - The TURBO sequence: Transition once, Loop for as long as the car's turbo is active, End once.
///     - The LRA sequence (the L + R + A abort, either tier): Transition once, Loop for as long as the bar
///       keeps filling, End once only if the player lets go early. The bar filling (the player leaving
///       the track) just stops it.
///     - One-shot JUMP, which stands in for the Airborne Start of the takeoff it causes.
///  1. IDLE: AIRBORNE while the car is genuinely in the air (CarController.IsAirborne, which already
///     ignores crests: its start transition once per takeoff, its loop, and its end transition once on
///     touchdown if the airborne art was on screen as the car landed), else the GROUNDED IDLE, blinking
///     at random. Coming back to it from anything else plays the Idle Transition first.
/// What "cut" means depends on the animation. A ONE-SHOT that is cut is gone for good, and one that starts
/// while a higher tier is on screen is skipped. Anything that LASTS (a sequence, a drift lean, limit
/// break) carries on underneath and comes back once uncovered if it's still going; a sequence keeps its
/// own clock and resumes on the exact frame it left, and one that started underneath shows from its
/// start. Every sequence also skips a part with no clip.
/// Limit break, drifting and airborne read the car, so they pause while the player is flying a Support
/// Ship (the box itself stays up: it is the player, not the vehicle). The rest still play then — credits
/// still land, and the parked car can still be struck.
///
/// Clips play through a small PlayableGraph rather than an Animator Controller, so each character is
/// just a list of clips and there are no transitions to wire per character. A clip keyed on a
/// SpriteRenderer (what dragging sprite frames into the Scene makes) drives a hidden SpriteRenderer
/// whose sprite is copied onto the UI Image each frame; a clip keyed on a UI Image drives the Image
/// directly.
///
/// Persistent and code-built like the other HUDs: added to the PlayerSystems object by
/// <see cref="PlayerInventory"/>, builds its own canvas, shown in gameplay scenes only.
/// </summary>
[DefaultExecutionOrder(1000)]
public class CharacterPortraitHUD : MonoBehaviour
{
    public static CharacterPortraitHUD Instance { get; private set; }

    // ---- Layout, in reference pixels (1920×1080). Measured from the user's concept mock-up. ----
    public const float BoxLeft = 47f;
    public const float BoxTop = 18f;
    public const float BoxSize = 155f;
    public const float BorderWidth = 6f;
    /// <summary>Bottom edge of the box, measured down from the top of the screen.</summary>
    public const float BoxBottom = BoxTop + BoxSize;
    /// <summary>Left edge for the top-left readouts that sit BESIDE the box (credits, SD, the Support
    /// Ship health bar), so they all clear it by the same gap.</summary>
    public const float SideIndent = 240f;

    static readonly Color Team1Color = new Color(0.80f, 0.11f, 0.10f);
    static readonly Color Team2Color = new Color(0.13f, 0.36f, 0.92f);
    static readonly Color SoloColor = new Color(0.04f, 0.04f, 0.04f);
    const float FillAlpha = 0.45f;   // the inner square: the team colour, see-through

    [Header("Drifting hard")]
    [Tooltip("How far over the steer stick must be (0..1) while drifting to count as drifting HARD.")]
    [Range(0.1f, 1f)] public float hardDriftSteer = 0.9f;
    [Tooltip("Once drifting hard, the stick must come back inside this before the portrait lets go, so a " +
             "stick wobbling at full lock doesn't flicker the animation.")]
    [Range(0f, 1f)] public float hardDriftRelease = 0.7f;

    // ---- UI ----
    private GameObject canvasGO;
    private Image fill;
    private readonly Image[] edges = new Image[4];
    private RectTransform characterRT;
    private Image characterImage;
    private SpriteRenderer spriteProxy;   // hidden: the target of SpriteRenderer-keyed clips
    private Animator animator;
    private Sprite lastProxySprite;
    private Sprite sizedSprite;           // the sprite the character rect was last sized for
    private float sizedSize = -1f;        // ...and the character's Size / Offset it was sized with
    private Vector2 sizedOffset;
    private float boxFrameHeight;         // height (sprite units) of the frame that fills the box; 0 = not measured yet
    private Color appliedColor = new Color(-1f, 0f, 0f, 0f);

    // ---- Playback ----
    private PlayableGraph graph;
    private AnimationPlayableOutput output;
    private AnimationClipPlayable playable;
    private AnimationClip playingClip;
    private float clipTime;

    // ---- Who ----
    private PortraitCharacter[] roster;
    private PortraitCharacter character;
    private string resolvedCarName;
    private GameObject boundCarGO;
    private CarController car;

    // ---- State ----
    // ---- Tiers (see the class summary) ----
    const int TierIdle = 1, TierInput = 2, TierEnvironment = 3;

    // Everything above the idle tier that can be on screen. Each keeps a stamp of when it last started, so
    // the newest in a tier can be found.
    enum Layer { Reaction, Boulder, LimitBreak, Lra, Turbo, Drift }
    private int stampCounter;
    private int reactionStamp, boulderStamp, limitBreakStamp, lraStamp, turboStamp, driftStamp;
    private readonly Layer[] candidates = new Layer[6];
    private int shownTier = TierIdle;  // the tier on screen at the last Step

    enum ReactionKind { None, Jump, Money, DroneHit, Lightning }

    static int TierOf(ReactionKind kind) => kind == ReactionKind.Jump ? TierInput : TierEnvironment;

    private ReactionKind reaction = ReactionKind.None;   // the one-shot playing (at most one at a time)
    private float reactionTimer;
    private bool restartClip;          // the next Play() starts its clip over even if it's the same clip

    // A Start > Loop > End sequence: the boulder hit, the LRA and the turbo. Each keeps its own clock (time into
    // the current part), which only runs while the sequence is on screen, so anything covering it pauses it
    // rather than skipping it.
    enum SeqPart { None, Start, Loop, End }
    sealed class Sequence
    {
        public SeqPart part;
        public float time;
        public bool shown;             // the last Step showed it...
        public bool advance;           // ...so this Step advances its clock
        public bool Running => part != SeqPart.None;
        /// <summary>From the top: the next time it shows, it shows its Start's first frame.</summary>
        public void Begin() { part = SeqPart.Start; time = 0f; shown = false; }
        public void Stop() => part = SeqPart.None;
        /// <summary>At the top of each Step: advance this Step only if the last one showed it.</summary>
        public void NewFrame() { advance = shown; shown = false; }
    }
    private readonly Sequence boulderSeq = new Sequence();
    private readonly Sequence lraSeq = new Sequence();
    private readonly Sequence turboSeq = new Sequence();

    private bool inAir;                // the car was airborne last Step (so a takeoff can be spotted)
    private float jumpTakeoffWindow;   // >0 = a jump just played, so the takeoff it causes skips Airborne Start
    // How long after a jump its takeoff can still come, on top of the car's airAbilitiesGracePeriod
    // (IsAirborne only turns on after that much airtime).
    const float JumpTakeoffSlack = 0.3f;
    private bool airborneShown;        // the last Step showed the airborne art (its start transition or loop)
    private bool landing;              // the last Step showed the Airborne End

    private int driftDir;              // -1 left, +1 right, 0 not drifting hard
    // Where a "transition once, then loop" pair is: Start = the transition is due (from frame one).
    enum Phase { Start, Transition, Hold }
    private Phase airbornePhase;
    private Phase driftPhase;
    private bool limitBreakOn;         // the car is past the speed barrier (and is being driven)
    private Phase limitBreakPhase;
    private bool inIdle;               // the last Step showed the idle state (idle, its transition or a blink)
    private Phase idlePhase = Phase.Hold;   // Hold = the idle loop itself

    private float idleTime;           // grounded-idle time since the last blink
    private float nextBlinkAt;
    private bool blinking;
    private float blinkTime;

    // =====================================================================
    //  Lifecycle
    // =====================================================================

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        BuildUI();
        BuildGraph();
    }

    void OnEnable()
    {
        if (PlayerInventory.Instance != null)
            PlayerInventory.Instance.CreditsEarned += OnCreditsEarned;
        LraAbortController.HoldStarted += OnLraStarted;
        LraAbortController.HoldCompleted += OnLraCompleted;
        SceneManager.sceneLoaded += OnSceneLoaded;
        GameplayHud.OnVisibilityChanged += ApplyVisibility;
        ApplyVisibility();
    }

    void OnDisable()
    {
        if (PlayerInventory.Instance != null)
            PlayerInventory.Instance.CreditsEarned -= OnCreditsEarned;
        LraAbortController.HoldStarted -= OnLraStarted;
        LraAbortController.HoldCompleted -= OnLraCompleted;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        GameplayHud.OnVisibilityChanged -= ApplyVisibility;
        BindCar(null);
    }

    void OnDestroy()
    {
        if (graph.IsValid()) graph.Destroy();
        if (Instance == this) Instance = null;
    }

    void OnSceneLoaded(Scene scene, LoadSceneMode mode) => ApplyVisibility();

    /// <summary>Shown in every gameplay scene, in BOTH views — the portrait is the player, not the car,
    /// so it stays up while they fly a Support Ship.</summary>
    void ApplyVisibility()
    {
        if (canvasGO != null) canvasGO.SetActive(GameplayHud.ShowShared);
    }

    void LateUpdate()
    {
        if (canvasGO == null || !canvasGO.activeSelf) return;

        // A new car is spawned per scene, so keep re-resolving the local one.
        var carGO = PlayerRegistry.LocalCar;
        if (carGO != boundCarGO) BindCar(carGO);

        string carName = SelectedCarName();
        if (character == null || carName != resolvedCarName) ResolveCharacter(carName);

        ApplyTeamColour();
        Step(Time.deltaTime);
    }

    // =====================================================================
    //  Who's driving
    // =====================================================================

    void BindCar(GameObject carGO)
    {
        if (car != null)
        {
            car.BoulderHit -= OnBoulderHit;
            car.LightningHit -= OnLightningHit;
            car.DroneHit -= OnDroneHit;
            car.TurboActivated -= OnTurbo;
            car.OnJumped -= OnCarJumped;
        }

        boundCarGO = carGO;
        car = carGO != null ? carGO.GetComponent<CarController>() : null;
        driftDir = 0;
        limitBreakOn = false;   // a fresh car breaking the barrier gets its transition
        inAir = false;          // ...and a fresh car in the air its airborne start
        jumpTakeoffWindow = 0f;
        airborneShown = false;  // a respawn isn't a landing: no Airborne End for the old car's fall
        landing = false;

        if (car != null)
        {
            car.BoulderHit += OnBoulderHit;
            car.LightningHit += OnLightningHit;
            car.DroneHit += OnDroneHit;
            car.TurboActivated += OnTurbo;
            car.OnJumped += OnCarJumped;
        }

        // Play-testing a scene directly has no Car Selection pick, so the car itself is the hint.
        if (carGO != null) ResolveCharacter(SelectedCarName());
    }

    static string SelectedCarName() =>
        SelectedCarStore.Instance != null ? SelectedCarStore.Instance.SelectedCarName ?? "" : "";

    void ResolveCharacter(string carName)
    {
        resolvedCarName = carName;
        if (roster == null) roster = Resources.LoadAll<PortraitCharacter>("Portraits");

        PortraitCharacter pick = null;

        // 1. The character listing the selected car.
        foreach (var c in roster)
            if (c != null && c.Drives(carName)) { pick = c; break; }

        // 2. No pick (e.g. a scene played directly): a character whose car name is in the car object's name.
        if (pick == null && boundCarGO != null)
        {
            string objName = boundCarGO.name;
            foreach (var c in roster)
            {
                if (c == null || c.carNames == null) continue;
                foreach (var n in c.carNames)
                    if (!string.IsNullOrWhiteSpace(n) &&
                        objName.IndexOf(n.Trim(), System.StringComparison.OrdinalIgnoreCase) >= 0) { pick = c; break; }
                if (pick != null) break;
            }
        }

        // 3. The fallback character, else whoever exists.
        if (pick == null)
            foreach (var c in roster)
                if (c != null && c.fallback) { pick = c; break; }
        if (pick == null && roster.Length > 0) pick = roster[0];

        if (pick == character) return;
        character = pick;

        // Fresh character, fresh state.
        reaction = ReactionKind.None;
        reactionTimer = 0f;
        boulderSeq.Stop();
        lraSeq.Stop();
        turboSeq.Stop();
        inAir = false;
        jumpTakeoffWindow = 0f;
        airborneShown = false;
        landing = false;
        driftDir = 0;
        limitBreakOn = false;
        shownTier = TierIdle;
        idlePhase = Phase.Hold;
        blinking = false;
        idleTime = 0f;
        RollNextBlink();
        playingClip = null;
        sizedSprite = null;

        // Show the idle's first frame straight away: it is the frame the scale is measured from (see
        // SizeCharacter), so measure it now rather than from whatever state happens to play first.
        boxFrameHeight = 0f;
        if (character != null) Play(character.idle, true, 0f);
    }

    void ApplyTeamColour()
    {
        Color c = SoloColor;
        if (MultiplayerWorld.IsMultiplayerGame && NetworkSessionManager.Instance != null)
        {
            // 0 = not assigned yet (it can lag a moment at match start); stays neutral until it lands.
            int team = NetworkSessionManager.Instance.LocalTeam();
            if (team == 1) c = Team1Color;
            else if (team == 2) c = Team2Color;
        }

        if (c == appliedColor) return;
        appliedColor = c;
        foreach (var e in edges) e.color = c;
        fill.color = new Color(c.r, c.g, c.b, FillAlpha);
    }

    // =====================================================================
    //  Reactions
    // =====================================================================

    /// <summary>Every boulder hit starts the boulder sequence over from Start, as the newest environmental
    /// animation.</summary>
    void OnBoulderHit()
    {
        if (character == null || !character.HasBoulderHit) return;   // no art for it yet
        boulderSeq.Begin();
        boulderStamp = ++stampCounter;
    }

    /// <summary>Every turbo starts the turbo sequence over from its Transition, as the newest input
    /// animation. Fired while an environmental animation is on screen, it starts underneath and shows
    /// once that's over, if the turbo is still going.</summary>
    void OnTurbo()
    {
        if (character == null || !character.HasTurbo) return;   // no art for it yet
        turboSeq.Begin();
        turboStamp = ++stampCounter;
    }

    /// <summary>Every LRA hold (L + R + A, either tier) starts the LRA sequence over from its Transition, as
    /// the newest input animation. Started while an environmental animation is on screen, it waits
    /// underneath and shows once that's over.</summary>
    void OnLraStarted()
    {
        if (character == null || !character.HasLra) return;   // no art for it yet
        lraSeq.Begin();
        lraStamp = ++stampCounter;
    }

    /// <summary>The bar filled and the player is leaving the track: the sequence just stops. The End is
    /// only for letting go early.</summary>
    void OnLraCompleted() => lraSeq.Stop();

    void OnLightningHit() => React(ReactionKind.Lightning);
    /// <summary>Raised only for a drone shot that actually knocked the car: DroneProjectile has already
    /// ruled out the Shield and its post-hit immunity window.</summary>
    void OnDroneHit() => React(ReactionKind.DroneHit);
    void OnCreditsEarned(int amount) => React(ReactionKind.Money);

    /// <summary>A jump (off the ground, or a midair Jet). When its animation plays, it stands in for the
    /// Airborne Start: already in the air, the airborne art goes back to its loop afterwards; on the ground,
    /// the takeoff it causes (IsAirborne turns on only after the car's air grace period) skips the Start.</summary>
    void OnCarJumped()
    {
        if (!React(ReactionKind.Jump)) return;
        airbornePhase = Phase.Hold;
        jumpTakeoffWindow = (car != null ? car.airAbilitiesGracePeriod : 0.4f) + JumpTakeoffSlack;
    }

    PortraitCharacter.Reaction ReactionFor(ReactionKind kind)
    {
        if (character == null) return null;
        switch (kind)
        {
            case ReactionKind.Lightning: return character.lightningHit;
            case ReactionKind.DroneHit: return character.droneHit;
            case ReactionKind.Money: return character.moneyGet;
            case ReactionKind.Jump: return character.jump;
        }
        return null;
    }

    /// <summary>Starts a one-shot reaction as the newest animation of its tier. False when it doesn't play:
    /// no art, or a higher tier is on screen (only the jump can meet one — the rest are the top tier).</summary>
    bool React(ReactionKind kind)
    {
        var r = ReactionFor(kind);
        if (r == null || !r.HasClip || r.Length <= 0f) return false;      // no art for it yet
        if (TierOf(kind) < shownTier) return false;                        // can't cut into a higher tier: skipped

        reaction = kind;
        reactionTimer = r.Length;
        reactionStamp = ++stampCounter;
        restartClip = true;
        return true;
    }

    // =====================================================================
    //  State → clip
    // =====================================================================

    void Step(float dt)
    {
        bool wasIdle = inIdle;
        inIdle = false;   // set again below only if this frame ends up in the idle state
        boulderSeq.NewFrame(); lraSeq.NewFrame(); turboSeq.NewFrame();   // likewise for the sequences
        bool wasAirborneShown = airborneShown, wasLanding = landing;
        airborneShown = landing = false;   // ...and the airborne art and its landing
        shownTier = TierIdle;              // ...and the tier on screen
        if (character == null) { ShowCharacter(false); return; }

        // Car-driven states only while actually driving it.
        bool driving = car != null && !GameplayHud.Piloting;

        // Takeoffs are spotted every frame, even under a reaction or sequence, so the Airborne Start waits
        // for whenever the airborne art next shows — unless a jump just stood in for it.
        if (jumpTakeoffWindow > 0f) jumpTakeoffWindow -= dt;
        // After a jump the car counts as airborne the moment it leaves the ground (AirborneTime > 0),
        // rather than after the air grace period IsAirborne waits out against crests. Otherwise a jump
        // animation shorter than that grace would drop back to the ground pose before the airborne one.
        bool airborne = driving && (car.IsAirborne || (jumpTakeoffWindow > 0f && car.AirborneTime > 0f));
        if (airborne && !inAir) airbornePhase = jumpTakeoffWindow > 0f ? Phase.Hold : Phase.Start;
        inAir = airborne;

        // The lasting car states are tracked every frame, shown or not, so each knows when it started.
        // Drifting hard counts only on the ground: IsDrifting is just the drift buttons, held or not.
        UpdateDriftDir(driving && !airborne);
        UpdateLimitBreak(driving);

        // A one-shot runs out on its own clock.
        if (reaction != ReactionKind.None)
        {
            reactionTimer -= dt;
            var r = ReactionFor(reaction);
            if (reactionTimer <= 0f || r == null || !r.HasClip)
            {
                reaction = ReactionKind.None;
                reactionTimer = 0f;
            }
        }

        // Tiers 3 and 2: whatever is going, the highest tier first and the newest first within a tier. The
        // first that has something to show takes the frame.
        int n = 0;
        if (reaction != ReactionKind.None) candidates[n++] = Layer.Reaction;
        if (boulderSeq.Running) candidates[n++] = Layer.Boulder;
        if (limitBreakOn) candidates[n++] = Layer.LimitBreak;
        if (lraSeq.Running) candidates[n++] = Layer.Lra;
        if (turboSeq.Running) candidates[n++] = Layer.Turbo;
        if (driftDir != 0) candidates[n++] = Layer.Drift;
        SortCandidates(n);

        for (int i = 0; i < n; i++)
        {
            if (!PlayLayer(candidates[i], dt)) continue;
            shownTier = TierOf(candidates[i]);
            // A one-shot that something else covered is cut for good.
            if (candidates[i] != Layer.Reaction) { reaction = ReactionKind.None; reactionTimer = 0f; }
            CancelBlink();
            return;
        }

        // Tier 1. Airborne: its start transition once per takeoff (queued above), then its loop. No airborne
        // art yet = the plain idle (no blink: blinking is a grounded idle).
        if (airborne)
        {
            CancelBlink();
            if (PlayTransitionThenHold(character.airborneStart, character.airborne, ref airbornePhase, dt))
                airborneShown = true;
            else
                Play(character.idle, true, dt);
            return;
        }

        // ...and touching down: the Airborne End, once.
        if (driving && (wasAirborneShown || wasLanding) && PlayLanding(wasAirborneShown, dt))
        {
            CancelBlink();
            return;
        }

        // The grounded idle, with a blink now and then. Arriving back from another state plays the Idle Transition
        //    first — but only if something else was really on screen: not at the start, and not after an
        //    airborne with no art of its own (which showed the idle anyway).
        inIdle = true;
        if (!wasIdle)
        {
            idlePhase = playingClip != null && playingClip != character.idle ? Phase.Start : Phase.Hold;
            if (idlePhase == Phase.Start && character.idleTransition != null)
                idleTime = 0f;   // let the idle settle before the next blink
        }
        if (PlayingTransition(character.idleTransition, ref idlePhase, dt)) return;

        if (blinking)
        {
            blinkTime += dt;
            if (character.blink != null && blinkTime < character.blink.length)
            {
                Play(character.blink, false, dt);
                return;
            }
            blinking = false;
            idleTime = 0f;
            RollNextBlink();
        }
        else
        {
            idleTime += dt;
            if (character.blink != null && idleTime >= nextBlinkAt)
            {
                blinking = true;
                blinkTime = 0f;
                restartClip = true;
                Play(character.blink, false, dt);
                return;
            }
        }
        Play(character.idle, true, dt);
    }

    // ---- Picking what shows ----

    int TierOf(Layer layer)
    {
        switch (layer)
        {
            case Layer.Reaction: return TierOf(reaction);
            case Layer.Boulder:
            case Layer.LimitBreak: return TierEnvironment;
        }
        return TierInput;   // the LRA, the turbo, drifting
    }

    int StampOf(Layer layer)
    {
        switch (layer)
        {
            case Layer.Reaction: return reactionStamp;
            case Layer.Boulder: return boulderStamp;
            case Layer.LimitBreak: return limitBreakStamp;
            case Layer.Lra: return lraStamp;
            case Layer.Turbo: return turboStamp;
        }
        return driftStamp;
    }

    /// <summary>True if <paramref name="a"/> goes before <paramref name="b"/>: a higher tier, or the same tier
    /// and started more recently.</summary>
    bool Outranks(Layer a, Layer b)
    {
        int ta = TierOf(a), tb = TierOf(b);
        return ta != tb ? ta > tb : StampOf(a) > StampOf(b);
    }

    /// <summary>Sorts the first <paramref name="n"/> candidates, the one that should show first at the front.</summary>
    void SortCandidates(int n)
    {
        for (int i = 1; i < n; i++)
        {
            Layer x = candidates[i];
            int j = i - 1;
            while (j >= 0 && Outranks(x, candidates[j])) { candidates[j + 1] = candidates[j]; j--; }
            candidates[j + 1] = x;
        }
    }

    /// <summary>Shows <paramref name="layer"/> this frame. False when it has nothing to show (no art for its
    /// current part, or a sequence that just finished), so the next candidate gets the frame.</summary>
    bool PlayLayer(Layer layer, float dt)
    {
        switch (layer)
        {
            case Layer.Reaction:
            {
                var r = ReactionFor(reaction);
                Play(r.clip, r.clip.isLooping, dt);
                return true;
            }
            case Layer.Boulder:
                return PlaySequence(boulderSeq, character.boulderHitStart, character.boulderHitLoop,
                                    character.boulderHitEnd, CameraFollow.BoulderHoldActiveFor(car), false, dt);
            case Layer.LimitBreak:
                return PlayTransitionThenHold(character.limitBreakTransition, character.limitBreak,
                                              ref limitBreakPhase, dt);
            case Layer.Lra:
                return PlaySequence(lraSeq, character.lraTransition, character.lraLoop, character.lraEnd,
                                    LraAbortController.HoldActive, true, dt);
            case Layer.Turbo:
                return PlaySequence(turboSeq, character.turboTransition, character.turboLoop, character.turboEnd,
                                    car != null && car.IsTurboActive, false, dt);
        }
        return PlayDrift(dt);
    }

    /// <summary>Runs a Start > Loop > End sequence (the boulder hit, the LRA, the turbo): Start once, Loop while
    /// <paramref name="holding"/> (the camera's boulder hold, the LRA bar filling, the car's turbo), End once,
    /// skipping any part that has no clip (so with no Loop it goes Start → End). The sequence keeps its own
    /// clock, advanced only on frames it was also shown on the frame before, so anything covering it pauses
    /// it and it resumes on the exact frame it left. False when the sequence isn't running (including the
    /// frame it finishes), or while it is waiting with nothing to show.
    ///
    /// <paramref name="endWaitsForRelease"/> (the LRA, whose End means "let go early"): with no Loop clip the
    /// End still waits for <paramref name="holding"/> to end, holding the Start's last frame meanwhile — or,
    /// with no Start either, showing nothing and letting whatever is underneath through.</summary>
    bool PlaySequence(Sequence seq, AnimationClip start, AnimationClip loop, AnimationClip end, bool holding,
                      bool endWaitsForRelease, float dt)
    {
        if (!seq.Running) return false;
        if (seq.advance) seq.time += dt;

        while (seq.Running)
        {
            AnimationClip clip;
            bool looping = false, done;
            switch (seq.part)
            {
                case SeqPart.Start:
                    clip = start;
                    done = PartPlayed(clip, seq.time);
                    break;
                case SeqPart.Loop:
                    if (holding && loop == null && endWaitsForRelease)
                    {
                        if (start == null) return false;
                        PlayAt(start, false, start.length);   // clamped to its last frame
                        seq.shown = true;
                        return true;
                    }
                    clip = loop;
                    looping = true;
                    done = clip == null || !holding;
                    break;
                default:   // End
                    clip = end;
                    done = PartPlayed(clip, seq.time);
                    break;
            }

            if (!done)
            {
                PlayAt(clip, looping, seq.time);
                seq.shown = true;
                return true;
            }

            // On to the next part, from its first frame.
            seq.part = seq.part == SeqPart.End ? SeqPart.None : seq.part + 1;
            seq.time = 0f;
        }
        return false;
    }

    /// <summary>A one-shot sequence part is over once its clock passes its length — or straight away if it
    /// has no clip. Its first frame always shows, even for a zero-length single-frame clip.</summary>
    static bool PartPlayed(AnimationClip clip, float time) => clip == null || (time > 0f && time >= clip.length);

    /// <summary>Plays the Airborne End after a landing. It starts (<paramref name="touchdown"/>) only when
    /// the airborne art was on screen the frame before, so a landing hidden under a higher tier
    /// gets none, and it carries on only while it was shown the frame before, so anything cutting into it
    /// drops it (the landing is over by then). False once it has played through, or with no clip.</summary>
    bool PlayLanding(bool touchdown, float dt)
    {
        AnimationClip end = character.airborneEnd;
        if (end == null) return false;
        if (touchdown) restartClip = true;   // from frame one
        else if (playingClip == end && clipTime >= end.length) return false;   // played through

        Play(end, false, dt);
        landing = true;
        return true;
    }

    /// <summary>Tracks which way (if any) the player is drifting hard, with release hysteresis. Left and
    /// right mean the STICK's direction — the way the driver is hauling the wheel — so a reverse drift
    /// leans the same way as a forward one for the same stick. <paramref name="canDrift"/> = driving the
    /// car, on the ground.</summary>
    void UpdateDriftDir(bool canDrift)
    {
        int prev = driftDir;
        if (!canDrift || !car.IsDrifting)
        {
            driftDir = 0;
        }
        else
        {
            float s = car.SteerInput;
            if (s <= -hardDriftSteer) driftDir = -1;
            else if (s >= hardDriftSteer) driftDir = 1;
            else if (Mathf.Abs(s) < hardDriftRelease) driftDir = 0;
            // between release and full lock: keep whatever it was
        }

        // A new lean (or a flick to the other side) starts with its transition, as the newest input animation.
        if (driftDir != 0 && driftDir != prev)
        {
            driftPhase = Phase.Start;
            driftStamp = ++stampCounter;
        }
    }

    /// <summary>Plays the current drift lean. False when this character has no art for that side.</summary>
    bool PlayDrift(float dt)
    {
        AnimationClip transition = driftDir < 0 ? character.driftLeftTransition : character.driftRightTransition;
        AnimationClip hold = driftDir < 0 ? character.driftLeftHold : character.driftRightHold;
        return PlayTransitionThenHold(transition, hold, ref driftPhase, dt);
    }

    /// <summary>Tracks the speed barrier. Breaking it (false → true) makes limit break the newest
    /// environmental animation and starts its transition. Holding the barrier doesn't replay it; dropping
    /// back under and breaking it again does.</summary>
    void UpdateLimitBreak(bool driving)
    {
        bool broken = driving && CameraFollow.SpeedBarrierBrokenFor(car);
        if (broken && !limitBreakOn)
        {
            limitBreakPhase = Phase.Start;
            limitBreakStamp = ++stampCounter;
        }
        limitBreakOn = broken;
    }

    /// <summary>Plays a "transition once, then loop the hold" pair (airborne, the drift leans, limit break).
    /// Phase.Start begins the transition from its first frame; once it has played through, the hold loops.
    /// No transition = straight to the hold; no hold = the transition's last frame holds. Something
    /// cutting in mid-transition (a reaction, say) means the transition starts over when this pair comes
    /// back; once it has finished, coming back goes straight to the hold. False when there's no art for
    /// either.</summary>
    bool PlayTransitionThenHold(AnimationClip transition, AnimationClip hold, ref Phase phase, float dt)
    {
        if (transition == null && hold == null) return false;
        if (PlayingTransition(transition, ref phase, dt)) return true;

        if (hold != null) Play(hold, true, dt);
        else Play(transition, false, dt);   // no hold art: the transition's last frame holds
        return true;
    }

    /// <summary>The transition half of a pair: Phase.Start starts <paramref name="transition"/> from its
    /// first frame, and while it is still playing this shows it and returns true. Once it has played through
    /// (or there is no transition) the phase moves on to Hold and this returns false, leaving the frame to
    /// the caller's loop.</summary>
    bool PlayingTransition(AnimationClip transition, ref Phase phase, float dt)
    {
        if (phase == Phase.Start)
        {
            phase = Phase.Transition;
            if (transition != null) restartClip = true;   // from frame one, even if it's already on screen
        }
        if (phase != Phase.Transition) return false;

        bool finished = transition == null
                        || (!restartClip && playingClip == transition && clipTime >= transition.length);
        if (finished) { phase = Phase.Hold; return false; }

        Play(transition, false, dt);
        return true;
    }

    void CancelBlink()
    {
        if (!blinking) return;
        blinking = false;
        idleTime = 0f;
        RollNextBlink();
    }

    void RollNextBlink()
    {
        float min = character != null ? character.blinkIntervalMin : 1f;
        float max = character != null ? character.blinkIntervalMax : 3f;
        nextBlinkAt = Random.Range(min, Mathf.Max(min, max));
    }

    // =====================================================================
    //  Playback
    // =====================================================================

    /// <summary>Shows <paramref name="clip"/> this frame, advancing it by <paramref name="dt"/>. Switching
    /// clips (or a pending restart) starts the clip from its first frame. A looping clip wraps; a
    /// one-shot holds its last frame.</summary>
    void Play(AnimationClip clip, bool loop, float dt)
    {
        if (clip == null) { ShowCharacter(false); return; }
        if (SwitchTo(clip)) clipTime = 0f;
        else clipTime += dt;
        ShowFrame(clip, loop);
    }

    /// <summary>Shows <paramref name="clip"/> at exactly <paramref name="time"/> seconds in — for a sequence
    /// that keeps its own clock (the boulder hit, the turbo), so it can pause under a reaction and resume.</summary>
    void PlayAt(AnimationClip clip, bool loop, float time)
    {
        if (clip == null) { ShowCharacter(false); return; }
        SwitchTo(clip);
        clipTime = time;
        ShowFrame(clip, loop);
    }

    /// <summary>Points the graph at <paramref name="clip"/> if it isn't already playing it (or a restart is
    /// pending). True when it switched, i.e. the clip is starting over.</summary>
    bool SwitchTo(AnimationClip clip)
    {
        if (clip == playingClip && !restartClip) return false;
        restartClip = false;
        if (playable.IsValid()) playable.Destroy();
        playable = AnimationClipPlayable.Create(graph, clip);
        playable.SetApplyFootIK(false);
        output.SetSourcePlayable(playable);
        playingClip = clip;
        // Forget the proxy's last frame so the new clip's first sprite always lands on the Image,
        // even when it happens to be the same sprite the last clip ended on.
        spriteProxy.sprite = null;
        lastProxySprite = null;
        return true;
    }

    /// <summary>Evaluates the playing clip at clipTime — wrapped if looping, else held on its last frame —
    /// and puts that frame on the Image.</summary>
    void ShowFrame(AnimationClip clip, bool loop)
    {
        float len = clip.length;
        float t = len <= 0f ? 0f
                : loop ? Mathf.Repeat(clipTime, len)
                : Mathf.Min(clipTime, Mathf.Max(0f, len - 0.0001f));
        playable.SetTime(t);
        graph.Evaluate(0f);

        // SpriteRenderer-keyed clips land on the hidden proxy; carry the frame over to the Image.
        if (spriteProxy.sprite != lastProxySprite)
        {
            lastProxySprite = spriteProxy.sprite;
            if (lastProxySprite != null) characterImage.sprite = lastProxySprite;
        }

        ShowCharacter(characterImage.sprite != null);
        SizeCharacter();
    }

    void ShowCharacter(bool show)
    {
        if (characterImage.enabled != show) characterImage.enabled = show;
    }

    /// <summary>Draws every frame at one scale per character, standing on the box's floor: each frame's
    /// bottom-centre sits on the bottom-centre of the inner square. A bigger Size (or a taller or wider
    /// frame) therefore grows up and out to the sides — where the art is allowed to spill — and never
    /// down through the bottom border. Sprite pivots play no part, so untrimmed frames with headroom
    /// line up exactly.
    ///
    /// Measured in sprite UNITS (pixels ÷ Pixels Per Unit), not pixels: a sheet bigger than its import
    /// Max Size is shrunk on import, which shrinks its sprites' pixel rects AND their pixels-per-unit by
    /// the same factor — George's 1140 px frames arrive as 1024 px — while the units stay put.
    ///
    /// Re-applied whenever Size or Offset changes too, so they can be tuned live in Play mode.</summary>
    void SizeCharacter()
    {
        Sprite s = characterImage.sprite;
        if (s == null) return;
        if (s == sizedSprite && character.size == sizedSize && character.offset == sizedOffset) return;
        sizedSprite = s;
        sizedSize = character.size;
        sizedOffset = character.offset;

        Vector2 units = s.rect.size / Mathf.Max(0.0001f, s.pixelsPerUnit);
        if (boxFrameHeight <= 0f) boxFrameHeight = Mathf.Max(0.0001f, units.y);   // the idle's first frame

        float inner = BoxSize - 2f * BorderWidth;
        float scale = inner * character.size / boxFrameHeight;   // reference px per sprite unit
        characterRT.sizeDelta = units * scale;
        characterRT.anchoredPosition = new Vector2(0f, BorderWidth) + character.offset;
    }

    // =====================================================================
    //  Build
    // =====================================================================

    void BuildGraph()
    {
        graph = PlayableGraph.Create("CharacterPortrait");
        graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);   // advanced by hand in Play()
        output = AnimationPlayableOutput.Create(graph, "Portrait", animator);
        graph.Play();
    }

    void BuildUI()
    {
        canvasGO = new GameObject("CharacterPortraitCanvas");
        DontDestroyOnLoad(canvasGO);
        var canvas = canvasGO.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 151;   // just above the other gameplay HUDs (150), so art that spills out sits on top
        var scaler = canvasGO.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        // The box, anchored to the top-left corner like the credits / SD readouts.
        var box = NewRect("PortraitBox", canvasGO.transform);
        box.anchorMin = box.anchorMax = box.pivot = new Vector2(0f, 1f);
        box.sizeDelta = new Vector2(BoxSize, BoxSize);
        box.anchoredPosition = new Vector2(BoxLeft, -BoxTop);

        // Inner square: the team colour, faded and see-through.
        var fillRT = NewRect("Fill", box);
        fillRT.anchorMin = Vector2.zero;
        fillRT.anchorMax = Vector2.one;
        fillRT.offsetMin = new Vector2(BorderWidth, BorderWidth);
        fillRT.offsetMax = new Vector2(-BorderWidth, -BorderWidth);
        fill = fillRT.gameObject.AddComponent<Image>();
        fill.raycastTarget = false;

        // Outline: four solid edges, so the see-through fill never shows a second layer of colour.
        edges[0] = Edge(box, "Top", new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0f, BorderWidth));
        edges[1] = Edge(box, "Bottom", new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, BorderWidth));
        edges[2] = Edge(box, "Left", new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(BorderWidth, 0f));
        edges[3] = Edge(box, "Right", new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(BorderWidth, 0f));

        // The character, last so it draws over the outline. No mask: it is allowed to spill out over the
        // top and sides. It STANDS on the inner square's floor — bottom-centre to bottom-centre — so it
        // grows upwards and outwards, never down through the bottom border (see SizeCharacter).
        characterRT = NewRect("Character", box);
        characterRT.anchorMin = characterRT.anchorMax = new Vector2(0.5f, 0f);
        characterRT.pivot = new Vector2(0.5f, 0f);
        characterRT.anchoredPosition = new Vector2(0f, BorderWidth);
        characterImage = characterRT.gameObject.AddComponent<Image>();
        characterImage.raycastTarget = false;
        characterImage.enabled = false;

        // Sprite clips made by dragging frames into the Scene key a SpriteRenderer, which a UI Image
        // isn't. This hidden one takes those keys; Play() copies its sprite onto the Image. It must stay
        // disabled — on an overlay canvas it would otherwise draw in the 3D world at pixel coordinates.
        spriteProxy = characterRT.gameObject.AddComponent<SpriteRenderer>();
        spriteProxy.enabled = false;

        animator = characterRT.gameObject.AddComponent<Animator>();
        animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

        ApplyTeamColour();
        UiLayer.Apply(canvasGO);   // keep code-built UI off the Default layer (see UiLayer)
    }

    static Image Edge(RectTransform parent, string name, Vector2 anchorMin, Vector2 anchorMax, Vector2 size)
    {
        var rt = NewRect(name, parent);
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = new Vector2(anchorMin.x == anchorMax.x ? anchorMin.x : 0.5f,
                               anchorMin.y == anchorMax.y ? anchorMin.y : 0.5f);
        rt.sizeDelta = size;
        rt.anchoredPosition = Vector2.zero;
        var img = rt.gameObject.AddComponent<Image>();
        img.raycastTarget = false;
        return img;
    }

    static RectTransform NewRect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return (RectTransform)go.transform;
    }
}
