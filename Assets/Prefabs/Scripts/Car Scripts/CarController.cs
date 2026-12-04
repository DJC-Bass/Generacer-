using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

/// <summary>
/// Arcade RAYCAST car controller. Replaces the old WheelCollider-based simulation,
/// whose suspension oscillated and shook the car on steep hills and loops at high
/// speed. Instead of physical wheel springs, this:
///
///   • Casts a ray down from each wheel anchor to find the ground, and reads each hit as
///     the smooth curve the track's flat mesh panels stand in for (see SmoothSurface), so
///     the creases between panels never reach the car.
///   • Holds ride height with a single damped hover force at the centre of mass
///     (no per-wheel spring torque, so nothing oscillates), square to the road, plus
///     exactly the push needed to follow the road's bend — so the height stays level
///     over hills, through dips and round loops at any speed.
///   • Drives orientation EXPLICITLY — turns the car with the road as it bends, aligns
///     its up to the ground normal and turns its heading directly.
///   • Uses a simple grip model (cancel sideways velocity) for cornering, softened
///     at the rear while drifting.
///
/// The existing prefab wiring is reused as-is: the four WheelCollider references are
/// kept (and DISABLED at runtime) purely so their transforms serve as ray anchors,
/// and the body's BoxCollider still handles drone hits / kill-floor triggers.
///
/// Public API (SpeedMph, IsTurboActive, IsLoopGravityCut, IsDrifting,
/// IsManuallyPitching) is unchanged so the camera and speedometer keep working.
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class CarController : MonoBehaviour
{
    [Header("Wheel Anchors (kept for ray origins; colliders are disabled at runtime)")]
    public WheelCollider wheelFL;
    public WheelCollider wheelFR;
    public WheelCollider wheelRL;
    public WheelCollider wheelRR;

    [Header("Wheel Meshes")]
    public Transform meshFL;
    public Transform meshFR;
    public Transform meshRL;
    public Transform meshRR;

    [Header("Speed")]
    [Tooltip("Top speed in mph — the same driving forward or in reverse.")]
    public float maxSpeedMph = 300f;
    [Tooltip("Acceleration at full throttle and low speed (m/s^2), forward (RT) and in reverse " +
             "(LT) alike. Falls off toward zero as the car nears its top speed.")]
    public float acceleration = 35f;
    [Tooltip("How quickly the car bleeds speed ABOVE its cap back down to it (m/s^2), driving " +
             "forward or in reverse. The cap is the base top speed times any turbo/loop/drift " +
             "multiplier. The car may exceed it while going downhill, then eases back once it " +
             "levels out or the boost ends.")]
    public float overspeedDamping = 20f;
    [Tooltip("How far the car must point down its direction of travel (nose-down driving forward, " +
             "tail-down in reverse) to count as 'going downhill' and be allowed to exceed top " +
             "speed without being clamped. ~0.05 ≈ 3 degrees.")]
    public float downhillThreshold = 0.05f;

    [Header("Ground Detection / Raycast")]
    [Tooltip("Layers the suspension rays test against. Should include the track, " +
             "shoulders, ramps and loops. Triggers are always ignored.")]
    public LayerMask groundMask = ~0;
    [Tooltip("How far below each wheel anchor the ray probes for ground (metres). " +
             "Must comfortably exceed Ride Height so the car still detects the surface " +
             "through suspension travel and over crests.")]
    public float suspensionRayLength = 1.6f;
    [Tooltip("Target height of the wheel anchors above the road, measured square to it (metres). " +
             "The hover force keeps the car floating at this height. Leave the body some room: on " +
             "rolled road the flat mesh panels fold along their diagonals and can sit up to ~20 cm " +
             "above the smooth surface the car rides.")]
    public float rideHeight = 0.5f;

    [Header("Suspension (hover)")]
    [Tooltip("Stiffness of the ride-height hover (acceleration units). Higher = the " +
             "car resists being pushed off ride height more strongly.")]
    public float springStrength = 130f;
    [Tooltip("Damping of the hover. Higher = less bounce. Keep high to stay smooth.")]
    public float springDamper = 16f;
    [Tooltip("How far the VISUAL wheel may travel up/down from its hub as the suspension " +
             "reacts to the ground (metres). Purely cosmetic — keeps the tyres on bumps " +
             "without ever detaching horizontally from the car.")]
    public float maxWheelTravel = 0.4f;

    [Header("Body Suspension (visual)")]
    [Tooltip("The body that bounces and leans on the wheels (see CarBodySuspension). Purely visual — the " +
             "physics car, its colliders and the wheels don't move. Empty = the child named CarBody.")]
    public Transform carBody;
    [Tooltip("How fast the body bounces up and down (bounces per second). Higher = a stiffer, quicker " +
             "bounce; lower = a softer, heavier one.")]
    public float bodyBounceFrequency = 1.8f;
    [Tooltip("How quickly a bounce dies away (0-1). Lower = more bounces after a landing; 1 = it settles " +
             "without bouncing back up.")]
    [Range(0.05f, 1f)] public float bodyBounceDamping = 0.3f;
    [Tooltip("How far the body dips (metres) landing at 10 m/s (22 mph) into the road. The dip scales with " +
             "the landing speed — twice as fast, twice as deep (up to Max Body Bounce) — and a drop four " +
             "times as high lands twice as fast. The same spring makes the body sink in dips and loops and " +
             "lift over crests.")]
    public float landingBounce = 0.05f;
    [Tooltip("The furthest the body moves up or down from rest (metres). It eases into this like a bump " +
             "stop rather than hitting it.")]
    public float maxBodyBounce = 0.15f;
    [Tooltip("How far the body leans OUT of a turn (degrees) per g of cornering force. Cornering force " +
             "grows with speed and with how hard the car turns, so a slow turn barely leans and a hard " +
             "turn at speed leans the most.")]
    public float bodyLeanPerG = 0.12f;
    [Tooltip("The furthest the body leans (degrees). It eases into this rather than hitting it.")]
    public float maxBodyLean = 7f;
    [Tooltip("How far the nose lifts under acceleration and dips under braking (degrees) per g.")]
    public float bodyPitchPerG = 0.2f;
    [Tooltip("The furthest the nose lifts or dips (degrees). It eases into this rather than hitting it.")]
    public float maxBodyPitch = 4f;
    [Tooltip("How fast the body rocks into a lean or pitch and back (rocks per second).")]
    public float bodyLeanFrequency = 1.5f;
    [Tooltip("How quickly the rocking dies away (0-1). Lower = it sways past upright a few times coming " +
             "out of a turn; 1 = it settles straight back.")]
    [Range(0.05f, 1f)] public float bodyLeanDamping = 0.45f;
    [Tooltip("Height above the bottom of the body (metres) that it leans and pitches around. 0 = it pivots " +
             "at its underside, so the roof swings out the most.")]
    public float bodyPivotHeight = 0f;

    [Header("Steering")]
    [Tooltip("Turn rate (degrees/second) at low speed.")]
    public float turnRateLowSpeed = 130f;
    [Tooltip("Turn rate (degrees/second) at top speed. Lower so the car isn't twitchy " +
             "at 300 mph.")]
    public float turnRateHighSpeed = 48f;
    [Tooltip("How quickly steering input ramps in/out. Higher = snappier.")]
    public float steerLerpSpeed = 6f;
    [Tooltip("How quickly the car's body settles flat onto the road (after a landing or a knock) " +
             "and swings round to its new heading when steering. Following the road's hills, dips, " +
             "loops and twists doesn't depend on this: the car turns with the road as it bends. " +
             "Higher = snappier, lower = floatier.")]
    public float orientationLerpSpeed = 12f;

    [Header("Grip")]
    [Tooltip("Fraction of sideways velocity removed each physics step (0-1). 1 = the " +
             "car tracks its forward direction perfectly (no slide); lower = looser.")]
    [Range(0f, 1f)] public float gripFactor = 0.9f;
    [Tooltip("How quickly grip blends from the drift grip back up to Grip Factor after a drift " +
             "ends (per second). Higher = snappier recovery; lower = eases out of the slide " +
             "more gradually.")]
    public float gripRecoverySpeed = 4f;

    [Header("Braking")]
    [Tooltip("Deceleration applied while braking (m/s^2).")]
    public float brakeStrength = 45f;
    [Tooltip("Gentle deceleration while coasting (no throttle, no brake) (m/s^2).")]
    public float engineBraking = 6f;

    [Header("Grip & Stability")]
    public Transform centerOfMass;

    [Header("Drift")]
    [Tooltip("Hold Brake (X) with Throttle (RT) to drift forward, or with Reverse (LT) to drift " +
         "backward — chain the two for a quick 180. The car keeps power but brakes softly, " +
         "loses grip, and gains heavy downforce so it slides in a controlled arc. Release X or " +
         "the trigger to leave the drift.")]
    [Range(0f, 1f)] public float driftGripFactor = 0.35f;
    [Tooltip("Deceleration while drifting (m/s^2) — much softer than the normal brake " +
             "so the car keeps rolling and slides rather than stopping.")]
    public float driftBrakeStrength = 8f;
    [Tooltip("Max downforce (Newtons at top speed) while drifting. Replaces the normal " +
         "braking downforce bonus to keep the sliding car planted.")]
    public float driftMaxDownforce = 30000f;
    [Tooltip("Turn rate (deg/s) at high speed while drifting — higher than the normal " +
         "high-speed rate so the player can counter-steer through a slide.")]
    public float driftTurnRateHighSpeed = 110f;
    [Tooltip("Top-speed multiplier while drifting — forward (RT + X) or in reverse (LT + X) — scaled " +
         "by how far the stick is steered. At full steer the cap reaches this multiple of Max Speed " +
         "(2 = 600 mph from 300); at half steer it's halfway (1.5x). The car accelerates up to the " +
         "raised cap; the normal cap (and overspeed damping) returns when the drift ends.")]
    public float driftMaxSpeedMultiplier = 2f;

    [Header("Downforce / Stick")]
    [Tooltip("Maximum downforce in Newtons at top speed, applied along -ground normal. " +
             "Scales with speed squared, so high-speed crests and loops stay planted.")]
    public float maxDownforce = 12000f;
    [Tooltip("Extra downforce multiplier while braking. 1 = no extra, 2 = double.")]
    public float brakingDownforceMultiplier = 2.5f;
    [Tooltip("Constant pull toward the surface while grounded (acceleration units). " +
             "Helps hug the track through dips. Stacked with Loop Stick Force on loops.")]
    public float groundStickForce = 8f;

    [Header("Hill Climb Assist")]
    [Tooltip("Counteracts gravity along the direction the car is driving (forward, or backward in " +
             "reverse) when climbing. 1.0 = no speed loss going uphill, 0.0 = full physics.")]
    [Range(0f, 1f)] public float hillGravityCompensation = 0.9f;
    [Tooltip("Extra acceleration multiplier when climbing, scaling with steepness.")]
    public float climbTorqueBoost = 1.5f;
    [Tooltip("Slope angle (degrees) at which the climb assist reaches full strength.")]
    public float fullAssistAngle = 25f;

    [Header("Air Drift")]
    [Tooltip("How fast the car can drift sideways while airborne (m/s).")]
    public float airDriftSpeed = 15f;
    [Tooltip("How quickly the car reaches max air-drift speed when input is held.")]
    public float airDriftAcceleration = 40f;

    [Header("Air Abilities")]
    [Tooltip("Seconds the car must be airborne before its air abilities (air drift, manual pitch, " +
             "air-brake dive, manual self-leveling) activate. Prevents them triggering on high-speed " +
             "crests and bumps.")]
    [FormerlySerializedAs("airDriftGracePeriod")]
    public float airAbilitiesGracePeriod = 0.4f;

    [Header("Manual Air Rotation (right stick)")]
    [Tooltip("How fast the player can manually pitch the car in midair — up/down on the right stick, " +
         "rotating on the local X axis (degrees/second). Available after the air-abilities grace period.")]
    public float manualPitchSpeed = 120f;
    [Tooltip("How fast the player can manually yaw the car in midair — left/right on the right stick, " +
         "rotating on the local Y axis (degrees/second; left = negative, right = positive). Available " +
         "after the air-abilities grace period.")]
    public float manualYawSpeed = 120f;
    [Tooltip("How fast the player can manually roll the car in midair — hold the reverse trigger " +
         "(Throttle -, default LT — inert while airborne) and push the right stick left/right, rotating " +
         "on the local Z axis (degrees/second; left = positive roll, right = negative). Available after " +
         "the air-abilities grace period.")]
    public float manualRollSpeed = 120f;
    [Tooltip("Extra gravity multiplier while braking midair. 1 = normal, 3 = triple. Available " +
         "after the air-abilities grace period at any orientation. Lets you dive to lower track levels.")]
    public float airBrakeGravityMultiplier = 3f;

    [Header("Gravity")]
    [Tooltip("Multiplies gravity while the car is AIRBORNE so it falls faster and feels less " +
             "floaty. 1 = normal, 2 = falls twice as fast. Applied off the ground only — the " +
             "hover suspension handles vertical support when grounded, so it never fights the " +
             "ride height or the loop stick force.")]
    public float gravityMultiplier = 2f;

    [Header("Air Drag")]
    [Tooltip("Horizontal air resistance while airborne (per-second decay rate). Bleeds the " +
             "car's horizontal momentum so it can't just coast across the whole level in the " +
             "air. Vertical motion is left untouched, so gravity / falling is unaffected. " +
             "0 = no air drag.")]
    public float airDrag = 0.5f;

    [Header("Turbo Boost")]
    [Tooltip("Multiplier applied to top speed and acceleration during turbo, forward or in reverse.")]
    public float turboMultiplier = 2f;
    [Tooltip("How long turbo lasts when activated (seconds).")]
    public float turboDuration = 2f;
    [Tooltip("Cooldown before turbo can be used again (seconds). 0 = no cooldown.")]
    public float turboCooldown = 0f;

    [Header("Turbo Tire Trails")]
    [Tooltip("Draw skid-mark trails from the rear tires while the Turbo Boost is active.")]
    public bool turboTrails = true;
    [Tooltip("How long each piece of trail stays on the track before it fades away (seconds).")]
    public float turboTrailTime = 1f;
    [Tooltip("Width of the tire trail at the tire, tapering to ~60% at its tail (metres).")]
    public float turboTrailWidth = 0.3f;
    [Tooltip("Trail colour. Its alpha fades to zero over the trail's lifetime.")]
    public Color turboTrailColor = new Color(0.08f, 0.08f, 0.08f, 0.75f);
    [Tooltip("Lifts the trail up the car's local Y off the ground contact (metres) so it sits ON TOP " +
             "of the track surface instead of bleeding into it (z-fighting). Small values, ~0.02–0.05.")]
    public float turboTrailHeightOffset = 0.03f;
    [Tooltip("Optional material for the trail. Leave empty to auto-build a simple alpha-blended one.")]
    public Material turboTrailMaterial;

    [Header("Jump")]
    [Tooltip("Instantaneous velocity (m/s) added along the car's local up when A is pressed.")]
    public float jumpVelocity = 12f;
    [Tooltip("If true, the car can only jump when grounded (always free). Uncheck to allow midair " +
             "jumps, which each spend a Jet.")]
    public bool jumpRequiresGround = true;
    [Tooltip("Suspension ray length used briefly right after a jump (metres). Shorter than the " +
             "normal ray so the ground 'lets go' quickly and even a small Jump Velocity can lift " +
             "the car off, instead of the hover spring instantly yanking it back to ride height.")]
    public float jumpSuspensionRayLength = 0.4f;
    [Tooltip("How long the shortened jump ray lasts after a jump (seconds). Make it long enough " +
             "to cover the hop's airtime, or the full-length ray re-catches the car mid-air and " +
             "the hover pulls it back down. The normal ray length returns afterward.")]
    public float jumpRayShortenDuration = 0.35f;

    [Header("Ability Costs")]
    [Tooltip("Each turbo boost consumes 1 of this inventory item. Blank = free.")]
    public string turboItemName = "Turbo";
    [Tooltip("Each MIDAIR jump consumes 1 of this inventory item; jumping off the ground is always " +
             "free. Blank = midair jumps are free too.")]
    public string jetItemName = "Jet";

    [Header("Loop Assist")]
    [Tooltip("Tag on loop track meshes. Used for the loop speed boost and the camera's " +
         "loop FOV kick.")]
    public string loopTag = "Loop";
    [Tooltip("up.up dot below this (just past vertical) flags the car as 'in a loop' " +
         "for the camera FOV kick.")]
    public float loopGravityDisableDot = -0.05f;
    [Tooltip("up.up dot above this clears the loop flag (hysteresis prevents flicker).")]
    public float loopGravityEnableDot = 0.10f;
    [Tooltip("Extra pull toward the surface while on a loop (acceleration units). Keeps " +
         "the car glued through the inverted apex.")]
    public float loopStickForce = 12f;
    [Tooltip("Multiplier applied to max speed and acceleration while on a loop, forward or in reverse.")]
    public double loopSpeedMultiplier = 2.0;

    // -------------------------------------------------------
    //  Internal
    // -------------------------------------------------------

    [Header("Drift Audio")]
    [Tooltip("Tire-screech volume at FULL stick deflection. Volume scales linearly from 0 (stick " +
             "centred — no squeal) up to this at full lock.")]
    [Range(0f, 1f)] public float driftScreechMaxVolume = 1f;
    [Tooltip("Tire-screech pitch at the shallowest drift steer.")]
    public float driftScreechMinPitch = 0.9f;
    [Tooltip("Tire-screech pitch at full drift steer.")]
    public float driftScreechMaxPitch = 1.5f;
    [Tooltip("How fast volume & pitch chase the stick (higher = snappier / near-instant, lower = " +
             "softer glide).")]
    public float driftScreechResponsiveness = 10f;
    [Tooltip("Track speed (mph) at which the screech reaches full volume. Volume scales with speed " +
             "below this and is silent at a standstill (stationary tires don't screech).")]
    public float driftScreechFullSpeedMph = 150f;
    [Tooltip("Spatial blend for the drift screech: 1 = 3D positional (others hear it), 0 = 2D.")]
    [Range(0f, 1f)] public float driftScreechSpatialBlend = 1f;
    [Tooltip("For 3D blend, distance in metres beyond which the drift screech fades out.")]
    public float driftScreechMaxDistance = 80f;

    private Rigidbody rb;
    private float throttleInput;
    private float steerInput;
    private float brakeInput;
    private float manualPitchInput;
    private float manualYawInput;
    private float smoothedSteer;          // steer input after lerp smoothing
    private float currentGrip;            // grip value, lerped back to gripFactor after a drift

    private float airborneTimer = 0f;
    private float turboTimer = 0f;
    private float turboCooldownTimer = 0f;
    private bool jumpRequested;
    private float jumpRayTimer;            // >0 = use the shortened jump suspension ray
                                           // or once the car reaches fully level (press again to re-arm)
    private bool isDrifting;
    private bool loopFlag;                // "in a loop" state for the camera (hysteresis)

    // Per-wheel ray results, filled each FixedUpdate (index 0..3 = FL,FR,RL,RR).
    private WheelCollider[] anchors;
    private Transform[] anchorTransforms;
    private Transform[] wheelMeshes;
    // Vertical distance (metres) from each wheel anchor straight down to the ground,
    // recorded each physics step. A scalar — NOT a world point — so the visual wheel
    // can be placed under the current hub without trailing behind at high speed.
    private readonly float[] groundDistance = new float[4];
    private readonly bool[] wheelGrounded = new bool[4];
    private readonly Collider[] wheelGroundCollider = new Collider[4];   // what each wheel's ray hit (null = no hit)
    private float[] wheelSpinAngle = new float[4];

    private bool grounded;
    private Vector3 groundNormal = Vector3.up;
    private float groundHeight;            // the grounded wheel anchors' average height above the smooth road
    private Vector3 groundTurn;            // how fast the road's normal is turning under the moving car (per second)
    private Collider groundCollider;

    /// <summary>Tightest bend (1 / radius in metres) the road can report. Guards against a sliver
    /// triangle's huge normal gradient; real track bends are hundreds of metres across.</summary>
    private const float MaxRoadCurvature = 0.1f;

    private GeneracerControls controls;
    private AudioSource driftSource;   // looping tire-screech while drifting

    /// <summary>0..1 volume drive for the tire screech: steering x speed, and zero whenever we are not
    /// actually drifting on the ground. RemoteCarManager replicates this so OTHER players hear this car
    /// drift. It deliberately excludes Drift Screech Max Volume (prefab tuning, identical on every
    /// machine) and the SFX slider (each listener's own setting) - the far side reapplies both.</summary>
    public float DriftScreechLevel { get; private set; }

    /// <summary>0..1 pitch drive (the raw |steer| stick). Tracked even while the screech is silent, so
    /// that when a drift starts the sound comes in already at the right pitch instead of sweeping up
    /// from the minimum - which is exactly what the owner hears.</summary>
    public float DriftScreechSteer { get; private set; }
    private bool wasAirborne;          // tracks the airborne -> grounded edge for the landing sound

    private TrailRenderer trailRL;     // rear-left turbo skid mark
    private TrailRenderer trailRR;     // rear-right turbo skid mark
    private bool trailsWereAirborne;   // rising edge of real airtime, to break the trail across a jump
    private float trailKickTimer;      // >0 forces the trail on for an external boost (BoostGate), no real turbo

    public bool IsTurboActive => turboTimer > 0f;
    /// <summary>True on any frame a rear tire is actually laying a turbo skid mark (a boost — real
    /// turbo, BoostGate kick or loop — AND that wheel grounded). Replicated to remote puppets so they
    /// can mirror the trail; see RemoteCarEffects.</summary>
    public bool TurboTrailsActive { get; private set; }
    /// <summary>True while the car is in the drift state (throttle + brake held).</summary>
    public bool IsDrifting => isDrifting;
    /// <summary>True while the car is past vertical on a loop (drives the camera FOV kick).</summary>
    public bool IsLoopGravityCut => loopFlag;
    public bool IsManuallyPitching { get; private set; }
    /// <summary>True while the car is genuinely airborne (off the ground past the brief grace
    /// window that ignores crests/bumps). Read by anti-air logic such as the homing boulders.</summary>
    public bool IsAirborne { get; private set; }
    /// <summary>Seconds since the car was last grounded — 0 while any wheel is on the ground, counting
    /// up while fully airborne. Lets external effects (e.g. the speed-barrier kick) apply their own
    /// grounded grace window.</summary>
    public float AirborneTime => airborneTimer;
    /// <summary>True while any wheel's ray is on the ground this physics step — no grace window, unlike
    /// <see cref="IsAirborne"/>. The body suspension reads it: off the ground the wheels carry nothing.</summary>
    public bool IsGrounded => grounded;

    /// <summary>Fired the moment a boulder strikes the car — a collision with anything on the Boulder
    /// layer, or (multiplayer client) the host's relayed boulder shove. The follow cameras use it to ride
    /// out the tumble a high-speed hit can cause.</summary>
    public event System.Action BoulderHit;

    /// <summary>Raises <see cref="BoulderHit"/>. Public for NpcReplicator, whose relayed shove is how a
    /// boulder reaches a client's car in multiplayer.</summary>
    public void NotifyBoulderHit() => BoulderHit?.Invoke();

    /// <summary>Fired the moment a lightning bolt strikes the car. Lightning is simulated on every machine
    /// (the host replicates each strike) and only hits the "Player"-tagged car, so this always fires on
    /// the victim's own machine. The driver portrait reacts to it.</summary>
    public event System.Action LightningHit;

    /// <summary>Raises <see cref="LightningHit"/>. Called by LightningHitDetector.</summary>
    public void NotifyLightningHit() => LightningHit?.Invoke();

    /// <summary>Fired when a drone projectile actually knocks this car (the pop-up and the lost speed): not
    /// for a shot the Shield blocks, nor one landing inside the immunity window after a previous drone hit.
    /// Always on the victim's own machine, where that call is made. The driver portrait reacts to it.</summary>
    public event System.Action DroneHit;

    /// <summary>Raises <see cref="DroneHit"/>. Called by DroneProjectile once a hit has been applied.</summary>
    public void NotifyDroneHit() => DroneHit?.Invoke();

    /// <summary>Fired the moment a Turbo fires (a Turbo was spent and the boost started).</summary>
    public event System.Action TurboActivated;

    /// <summary>The raw steer stick this frame, -1 (full left) .. +1 (full right). The driver portrait
    /// reads it to tell a hard drift from a gentle one.</summary>
    public float SteerInput => steerInput;

    /// <summary>True if any wheel's suspension ray is currently resting on a collider whose layer is in
    /// <paramref name="layers"/>. Lets the follow cameras tell real ground (the track) apart from things
    /// the car can merely perch on, such as boulders and fans.</summary>
    public bool IsGroundedOnLayers(LayerMask layers)
    {
        for (int i = 0; i < wheelGroundCollider.Length; i++)
        {
            Collider c = wheelGroundCollider[i];
            if (c != null && (layers.value & (1 << c.gameObject.layer)) != 0) return true;
        }
        return false;
    }
    /// <summary>Right-stick X/Y (the rebindable Yaw and Pitch axes) as the car read them this frame.
    /// Exposed so the follow cameras can drive their grounded swivel from the SAME reading the air
    /// rotation uses — one stick poll, one set of rebinds, no second InputActionAsset to keep in sync.</summary>
    public float ManualYawInput => manualYawInput;
    /// <inheritdoc cref="ManualYawInput"/>
    public float ManualPitchInput => manualPitchInput;

    /// <summary>Fired the moment the car successfully fires its Jet (a jump that spent a Jet and
    /// launched). Accessories such as JetFlames subscribe to flare on jump.</summary>
    public event System.Action OnJumped;

    private const float MS_TO_MPH = 2.23694f;
    private const float MPH_TO_MS = 1f / MS_TO_MPH;

    public float SpeedMph => rb != null ? rb.linearVelocity.magnitude * MS_TO_MPH : 0f;

    // -------------------------------------------------------
    //  Setup
    // -------------------------------------------------------

    void OnEnable()
    {
        if (controls == null)
        {
            controls = new GeneracerControls();
            InputRebinding.ApplyOverridesTo(controls.asset);   // honour the player's saved control rebinds
        }
        controls.Driving.Enable();
        InputRebinding.OverridesChanged += ReapplyOverrides;   // pick up an in-game rebind immediately
    }

    void OnDisable()
    {
        InputRebinding.OverridesChanged -= ReapplyOverrides;
        controls?.Driving.Disable();
    }

    void ReapplyOverrides() { if (controls != null) InputRebinding.ApplyOverridesTo(controls.asset); }

    void Start()
    {
        rb = GetComponent<Rigidbody>();
        if (centerOfMass != null)
            rb.centerOfMass = centerOfMass.localPosition;

        currentGrip = gripFactor;

        anchors = new[] { wheelFL, wheelFR, wheelRL, wheelRR };
        wheelMeshes = new[] { meshFL, meshFR, meshRL, meshRR };
        anchorTransforms = new Transform[4];
        for (int i = 0; i < 4; i++)
        {
            // Disable the WheelCollider so it exerts no physics — we only want its
            // transform as a ray origin. Keep a cached transform reference.
            if (anchors[i] != null)
            {
                anchors[i].enabled = false;
                anchorTransforms[i] = anchors[i].transform;
            }
        }

        SetUpDriftAudio();
        SetUpTurboTrails();
        CarBodySuspension.Attach(gameObject, this);   // the body's visual bounce and lean

        boulderLayer = LayerMask.NameToLayer("Boulder");
    }

    private int boulderLayer = -1;   // resolved in Start; -1 = no Boulder layer, so no hits reported

    void OnCollisionEnter(Collision collision)
    {
        if (boulderLayer >= 0 && collision.collider != null
            && collision.collider.gameObject.layer == boulderLayer)
            NotifyBoulderHit();
    }

    // -------------------------------------------------------
    //  Input
    // -------------------------------------------------------

    /// <summary>
    /// Hard input lock for the local car: throttle, steering and the aerial stick all read as neutral,
    /// and every button is ignored. Unlike <see cref="MenuState.AnyOpen"/> — which only gates the
    /// BUTTONS, leaving the car fully drivable — this takes the car away from the player completely.
    ///
    /// Set while a hub player is flying a Support Ship from the PilotControlCenter: the sticks belong to
    /// the ship, so the car must not respond to them. Deliberately NOT a physics freeze. The car stays a
    /// normal dynamic body so a rival can still shove the distracted pilot off the pad — which is
    /// exactly how the user wants that fight to work.
    /// </summary>
    public static bool InputSuppressed;

    void Update()
    {
        if (InputSuppressed)
        {
            throttleInput = steerInput = manualPitchInput = manualYawInput = brakeInput = 0f;

            UpdateWheelMeshes();
            UpdateTurboTrails();
            UpdateDriftAudio();
            return;
        }

        throttleInput = controls.Driving.Throttle.ReadValue<float>();   // RT - LT, -1..1
        steerInput = controls.Driving.Steer.ReadValue<float>();
        manualPitchInput = controls.Driving.Pitch.ReadValue<float>();
        manualYawInput = controls.Driving.Yaw.ReadValue<float>();
        brakeInput = (!MenuState.AnyOpen && controls.Driving.Brake.IsPressed()) ? 1f : 0f;

        if (!MenuState.AnyOpen && controls.Driving.Turbo.triggered)
            TryActivateTurbo();

        // A = jump. Suppressed during the L+R+A LRA abort gesture so it doesn't also
        // fire a jump (and spend a Jet).
        if (!MenuState.AnyOpen && controls.Driving.Jump.triggered && !BothTriggersHeld())
            jumpRequested = true;

        UpdateWheelMeshes();
        UpdateTurboTrails();
        UpdateDriftAudio();
        UpdateLandingAudio();
    }

    void SetUpDriftAudio()
    {
        driftSource = gameObject.AddComponent<AudioSource>();
        driftSource.loop = true;
        driftSource.playOnAwake = false;
        driftSource.spatialBlend = driftScreechSpatialBlend;   // 3D by default so others hear it
        driftSource.rolloffMode = AudioRolloffMode.Linear;
        driftSource.minDistance = 5f;
        driftSource.maxDistance = driftScreechMaxDistance;
        driftSource.dopplerLevel = 0f;   // pitch is driven by steering — kill doppler so the car's motion doesn't shift it
        driftSource.volume = 0f;
        driftSource.pitch = driftScreechMinPitch;

        var lib = AudioManager.Instance != null ? AudioManager.Instance.Library : null;
        if (lib != null && lib.driftScreech != null)
        {
            driftSource.clip = lib.driftScreech;
            driftSource.Play();   // runs at volume 0; UpdateDriftAudio fades it in while drifting
        }
    }

    /// <summary>Drives the looping tire-screech while drifting on the GROUND. Volume and pitch TARGET
    /// the RAW steering (|stick|) — volume also scales with track SPEED (silent at a standstill), and
    /// the whole thing is cut when airborne or not drifting. The source then eases toward those targets
    /// at Drift Screech Responsiveness (higher = snappier / near-instant, lower = softer glide).</summary>
    void UpdateDriftAudio()
    {
        if (driftSource == null || driftSource.clip == null) return;

        float steer = Mathf.Clamp01(Mathf.Abs(steerInput));                           // raw stick
        float speed = Mathf.Clamp01(SpeedMph / Mathf.Max(1f, driftScreechFullSpeedMph));
        float sfx = AudioManager.Instance != null ? AudioManager.Instance.SfxVolume : 1f;

        // Only while drifting AND grounded — no tire squeal in the air.
        bool screeching = isDrifting && !IsAirborne;

        float targetVol = screeching ? driftScreechMaxVolume * steer * speed * sfx : 0f;
        float targetPitch = Mathf.Lerp(driftScreechMinPitch, driftScreechMaxPitch, steer);

        // Smoothing pass: ease toward the targets (frame-rate independent).
        float k = 1f - Mathf.Exp(-driftScreechResponsiveness * Time.deltaTime);
        driftSource.volume = Mathf.Lerp(driftSource.volume, targetVol, k);
        driftSource.pitch = Mathf.Lerp(driftSource.pitch, targetPitch, k);

        // Hand the two DRIVES (not the smoothed result) to the replication stream: the far side runs
        // the identical easing at the identical responsiveness, so a 30 Hz stream still yields one
        // continuous screech rather than 30 volume steps a second.
        DriftScreechLevel = screeching ? Mathf.Clamp01(steer * speed) : 0f;
        DriftScreechSteer = steer;
    }

    /// <summary>Plays a one-shot the moment the car touches down after real airtime — the grace-based
    /// IsAirborne going true -> false — so small bumps don't trigger it. 3D at the car, like the other
    /// vehicle sounds.</summary>
    void UpdateLandingAudio()
    {
        bool airborne = IsAirborne;
        if (wasAirborne && !airborne)
        {
            AudioManager.PlayCarLanding(transform.position);
            RemoteCarManager.ReportCarSound(RemoteCarManager.CarSound.Landing, transform.position);
        }
        wasAirborne = airborne;
    }

    void FixedUpdate()
    {
        if (turboTimer > 0f) turboTimer -= Time.fixedDeltaTime;
        if (turboCooldownTimer > 0f) turboCooldownTimer -= Time.fixedDeltaTime;
        if (jumpRayTimer > 0f) jumpRayTimer -= Time.fixedDeltaTime;

        ProbeGround();          // fills grounded / groundNormal / per-wheel contacts
        UpdateLoopFlag();

        airborneTimer = grounded ? 0f : airborneTimer + Time.fixedDeltaTime;

        if (jumpRequested)
        {
            jumpRequested = false;
            TryJump();
        }

        UpdateDriftState();

        bool inRealAir = airborneTimer >= airAbilitiesGracePeriod;
        IsAirborne = inRealAir;

        if (grounded)
        {
            // On the ground: hover, steer/align to the surface, grip, drive, stick.
            ApplyHover();
            ApplyOrientation();
            ApplyGrip();
            ApplyDriveAndBrake();
            ApplyDownforce();

            IsManuallyPitching = false;   // reset the air state for the next airtime
        }
        else if (inRealAir)
        {
            // Airborne past the grace window — gravity rules; the player gets air control, entirely on
            // the right stick: pitch up/down, yaw left/right, roll left/right while holding LT. With no
            // stick input the car's rotation is left to normal physics.
            //
            // There used to be a HOLD-Y self-level here as well. It was removed (2026-08-27) for two
            // reasons: manual rotation already covers everything it did, and Y is the grapple's reel
            // modifier — so every attempt to reel in while airborne also snapped the car flat.
            ApplyManualAirRotation();

            // Air abilities run at ANY orientation past the grace period (the drift math is lossless
            // in every pose — even sideways or inverted): air drift slides the car like a steady
            // side-wind, and braking dives.
            ApplyAirDrift();
            ApplyAirBrakeGravity();

            // Bleed horizontal momentum so the car can't fly across the level (gravity untouched).
            ApplyAirDrag();
        }
        // else: a brief hop within the grace window — just coast ballistically.

        // Extra gravity while airborne so the car falls faster and feels less floaty. The
        // hover spring handles vertical support on the ground, so this applies off the
        // ground only — it never fights the ride height or the loop stick force.
        if (!grounded)
            ApplyGravityMultiplier();
    }

    // -------------------------------------------------------
    //  Ground probing
    // -------------------------------------------------------

    /// <summary>
    /// Casts a ray straight down (in car space) from each wheel anchor, recording
    /// contacts and averaging the smooth road under them (see SmoothSurface): its normal,
    /// the anchors' height above it, and how fast it turns as the car moves.
    /// </summary>
    void ProbeGround()
    {
        Vector3 down = -transform.up;
        Vector3 velocity = rb.linearVelocity;
        Vector3 normalSum = Vector3.zero, turnSum = Vector3.zero;
        float heightSum = 0f;
        int hits = 0;
        groundCollider = null;

        // Briefly after a jump the ray is shortened so the hover spring releases the car and a
        // small Jump Velocity can actually lift it off; otherwise the full ray length is used.
        float rayLen = jumpRayTimer > 0f ? jumpSuspensionRayLength : suspensionRayLength;

        for (int i = 0; i < 4; i++)
        {
            wheelGrounded[i] = false;
            wheelGroundCollider[i] = null;
            Transform a = anchorTransforms[i];
            if (a == null) continue;

            if (Physics.Raycast(a.position, down, out RaycastHit hit,
                                 rayLen, groundMask,
                                 QueryTriggerInteraction.Ignore))
            {
                wheelGrounded[i] = true;
                wheelGroundCollider[i] = hit.collider;
                groundDistance[i] = hit.distance;   // gap to the visible panel, for the wheel meshes and trails

                // The hover and orientation follow the smooth road rather than the flat panel the ray
                // landed on. Anything that isn't a track-style mesh just uses the hit as-is.
                Vector3 n = hit.normal, contact = hit.point, turn = Vector3.zero;
                if (SmoothSurface.TryGet(hit, out SmoothSurface.Sample road))
                {
                    n = road.normal;
                    contact = road.point;
                    turn = Vector3.ClampMagnitude(road.Turn(velocity), MaxRoadCurvature * velocity.magnitude);
                }
                normalSum += n;
                turnSum += turn;
                heightSum += Vector3.Dot(a.position - contact, n);
                hits++;
                if (groundCollider == null) groundCollider = hit.collider;
            }
            else
            {
                // No hit — record full droop for the visual wheel.
                groundDistance[i] = rayLen;
            }
        }

        grounded = hits > 0;
        groundNormal = grounded ? (normalSum / hits).normalized : Vector3.up;
        groundHeight = grounded ? heightSum / hits : 0f;
        groundTurn = grounded ? Vector3.ProjectOnPlane(turnSum / hits, groundNormal) : Vector3.zero;
    }

    /// <summary>
    /// Single damped hover force at the centre of mass that keeps the car floating at
    /// ride height above the smooth road. Applied at the COM (no torque) so it can
    /// never induce the rotational oscillation the WheelColliders suffered from.
    ///
    /// Everything is measured square to the road, not along the car's own up, which
    /// lags the road slightly through any bend: at 300 mph even a small lag made the
    /// damper read the car's forward speed as climbing off the road and push it down.
    /// </summary>
    void ApplyHover()
    {
        // The road bends under the car: to hold its height through a dip, over a crest or round
        // a loop it needs a push along the normal of -v·(dn/dt). Supplying that directly keeps
        // the ride level at any speed, so the spring only settles small errors instead of
        // absorbing every change of slope.
        float bend = -Vector3.Dot(rb.linearVelocity, groundTurn);

        // Speed off the road at the middle of the coming physics step, so the bend push itself
        // isn't mistaken for the car moving away from the surface and damped back out.
        float normalSpeed = Vector3.Dot(rb.linearVelocity, groundNormal) + 0.5f * bend * Time.fixedDeltaTime;

        float offset = rideHeight - groundHeight;               // + = too low, push up
        float accel = offset * springStrength - normalSpeed * springDamper + bend;

        rb.AddForce(groundNormal * accel, ForceMode.Acceleration);
    }

    // -------------------------------------------------------
    //  Orientation + steering (explicit, smooth)
    // -------------------------------------------------------

    /// <summary>
    /// Turns the car with the road as it bends, then turns its heading by the speed-scaled
    /// steer rate and aligns its up to the ground normal, in a single smoothed MoveRotation.
    /// Driving orientation directly (rather than via wheel springs) is what keeps hills and
    /// loops shake-free.
    /// </summary>
    void ApplyOrientation()
    {
        smoothedSteer = Mathf.Lerp(smoothedSteer, steerInput, steerLerpSpeed * Time.fixedDeltaTime);

        float speedFactor = Mathf.Clamp01(SpeedMph / maxSpeedMph);
        float curved = Mathf.Pow(speedFactor, 0.6f);
        float highRate = isDrifting ? driftTurnRateHighSpeed : turnRateHighSpeed;
        float turnRate = Mathf.Lerp(turnRateLowSpeed, highRate, curved);

        // Only turn when actually moving, scaled by how fast (parked cars don't spin).
        float moveScale = Mathf.Clamp01(rb.linearVelocity.magnitude / 4f);

        // Flip the steering yaw when reversing so the car curves toward the way the front
        // wheels point (like a real car backing up), instead of mirroring it. Normally that
        // follows the momentum; while drifting the TRIGGER decides instead — a reverse drift
        // (LT + X) always steers reversed and a forward drift (RT + X) always steers forward —
        // so switching between them mid-slide swings the car the intended way straight away,
        // rather than only once the momentum has turned around.
        bool steerReversed = isDrifting
            ? throttleInput < 0f
            : Vector3.Dot(rb.linearVelocity, transform.forward) < 0f;
        if (steerReversed) moveScale = -moveScale;

        float yawDelta = smoothedSteer * turnRate * moveScale * Time.fixedDeltaTime;

        // Turn the car with the road over this step: by the time the step lands the car is
        // further along, where the road's normal has turned on by groundTurn * dt. Carrying the
        // car round with it (and aiming at that normal) means it never trails behind the surface
        // through a dip, over a crest or round a loop. The lerp below only has to settle real
        // misalignment, such as a landing.
        Vector3 normalAhead = (groundNormal + groundTurn * Time.fixedDeltaTime).normalized;
        Quaternion rot = Quaternion.FromToRotation(groundNormal, normalAhead) * rb.rotation;

        // Rotate the current forward around the ground normal, then re-seat it on the
        // plane so the heading rides the surface.
        Vector3 fwd = Quaternion.AngleAxis(yawDelta, normalAhead) * (rot * Vector3.forward);
        fwd = Vector3.ProjectOnPlane(fwd, normalAhead);
        if (fwd.sqrMagnitude < 1e-5f) fwd = rot * Vector3.forward;

        Quaternion target = Quaternion.LookRotation(fwd.normalized, normalAhead);
        float t = 1f - Mathf.Exp(-orientationLerpSpeed * Time.fixedDeltaTime);
        rb.MoveRotation(Quaternion.Slerp(rot, target, t));

        // Damp residual spin so collisions/bumps don't fight the explicit orientation.
        rb.angularVelocity = Vector3.Lerp(rb.angularVelocity, Vector3.zero,
                                          orientationLerpSpeed * Time.fixedDeltaTime);
    }

    /// <summary>
    /// Cancels the chosen fraction of sideways velocity so the car tracks its forward
    /// direction. The rear "breaks loose" while drifting via a much lower grip factor.
    /// </summary>
    void ApplyGrip()
    {
        // Snap to the low drift grip while drifting (so the slide starts crisply), then blend
        // back up to the standard grip once the drift ends — the car eases out of the slide
        // instead of snapping straight to full grip.
        if (isDrifting)
            currentGrip = driftGripFactor;
        else
            currentGrip = Mathf.Lerp(currentGrip, gripFactor, gripRecoverySpeed * Time.fixedDeltaTime);

        Vector3 vel = rb.linearVelocity;
        Vector3 right = transform.right;
        float lateral = Vector3.Dot(vel, right);
        rb.linearVelocity = vel - right * (lateral * currentGrip);
    }

    // -------------------------------------------------------
    //  Drive / brake
    // -------------------------------------------------------

    void ApplyDriveAndBrake()
    {
        float turbo = IsTurboActive ? turboMultiplier : 1f;
        float loopMult = loopFlag ? (float)loopSpeedMultiplier : 1f;

        float maxMs = maxSpeedMph * MPH_TO_MS * turbo * loopMult;

        // While drifting, raise the top-speed cap with the steering angle: full stick = the
        // full drift multiplier (e.g. 2x -> 600 mph), scaling linearly down to 1x at centre.
        // Forward AND reverse drifts: reverse top speed is this same cap, so a reverse drift
        // (LT + X) backs up toward the raised cap too, and a 180 chained between the two keeps
        // its speed for as long as the stick stays over.
        if (isDrifting)
            maxMs *= 1f + (driftMaxSpeedMultiplier - 1f) * Mathf.Abs(steerInput);

        Vector3 fwd = transform.forward;
        float fwdSpeed = Vector3.Dot(rb.linearVelocity, fwd);

        // --- Throttle (RT) / reverse (LT) ---
        // Exact mirror images: the same acceleration, the same turbo / loop / drift multipliers
        // and top speed, the same climb assist, the same fade near the cap — reverse just pushes
        // the other way, so the car drives identically in either direction.
        if (Mathf.Abs(throttleInput) > 0.05f)
        {
            Vector3 push = fwd * Mathf.Sign(throttleInput);   // the way this trigger drives the car

            // Fade out near top speed in the direction being pushed. Pushing against the motion —
            // RT while rolling backwards, LT while rolling forwards — gets the full push, so either
            // trigger brakes the car to a stop and then drives it off the other way.
            float speedRatio = Mathf.Clamp01(Mathf.Max(Vector3.Dot(rb.linearVelocity, push), 0f)
                                             / Mathf.Max(maxMs, 0.01f));
            float accel = acceleration * turbo * loopMult * ClimbBoost(push)
                        * (1f - speedRatio * speedRatio)        // fade out near top speed
                        * Mathf.Abs(throttleInput);
            rb.AddForce(push * accel, ForceMode.Acceleration);
            ApplyHillGravityCompensation(push);
        }

        // --- Braking (X) ---
        if (brakeInput > 0.05f)
        {
            float decel = (isDrifting ? driftBrakeStrength : brakeStrength) * brakeInput;
            ApplyForwardDecel(fwd, fwdSpeed, decel);
        }
        else if (Mathf.Abs(throttleInput) < 0.05f)
        {
            // Coasting — gentle engine braking.
            ApplyForwardDecel(fwd, fwdSpeed, engineBraking);
        }

        // Ease any speed over the cap back down to it. While drifting that cap is the raised,
        // steer-scaled value computed above (up to ~600 mph at full steer); when the drift ends
        // the cap drops back to normal and overspeed damping bleeds the excess off.
        ApplyTopSpeedClamp(maxMs);
    }

    /// <summary>Reduces the forward component of velocity toward zero by decel*dt.</summary>
    void ApplyForwardDecel(Vector3 fwd, float fwdSpeed, float decel)
    {
        float newSpeed = Mathf.MoveTowards(fwdSpeed, 0f, decel * Time.fixedDeltaTime);
        rb.linearVelocity += fwd * (newSpeed - fwdSpeed);
    }

    /// <summary>
    /// Eases speed along the car's axis back down to allowedMaxMs (base top speed × turbo × loop
    /// × drift) when it's over the cap — driving forward OR backing up. Skipped while travelling
    /// downhill, so gravity can still carry the car past its top speed; once it levels out (or
    /// the turbo/loop boost or drift ends) the excess bleeds off at overspeedDamping instead of
    /// coasting forever with no drag.
    ///
    /// ⚠️ Reverse needs this as much as forward: the reverse trigger's push only fades out AT the
    /// cap, it never pulls back from above it — so without this a reverse drift's raised cap
    /// would leave the car backing up at drift speed long after the drift ended.
    /// </summary>
    void ApplyTopSpeedClamp(float allowedMaxMs)
    {
        Vector3 fwd = transform.forward;
        float fwdSpeed = Vector3.Dot(rb.linearVelocity, fwd);
        float dir = Mathf.Sign(fwdSpeed);            // +1 driving forward, -1 backing up

        if (Mathf.Abs(fwdSpeed) <= allowedMaxMs) return;   // under the cap — nothing to do
        if (dir * fwd.y < -downhillThreshold) return;      // travelling downhill — let gravity win

        float eased = Mathf.MoveTowards(fwdSpeed, dir * allowedMaxMs,
                                        overspeedDamping * Time.fixedDeltaTime);
        rb.linearVelocity += fwd * (eased - fwdSpeed);
    }

    /// <summary>Extra acceleration multiplier when climbing — driving uphill along
    /// <paramref name="drive"/> (the car's forward, or its backward when reversing) — scaling with
    /// steepness.</summary>
    float ClimbBoost(Vector3 drive)
    {
        float climbDot = drive.y;
        if (climbDot <= 0f) return 1f;
        float climbAngle = Mathf.Asin(Mathf.Clamp(climbDot, -1f, 1f)) * Mathf.Rad2Deg;
        float climbFactor = Mathf.Clamp01(climbAngle / fullAssistAngle);
        return 1f + climbTorqueBoost * climbFactor;
    }

    /// <summary>Cancels gravity's pull back down the slope so the car doesn't bleed speed
    /// climbing steep hills — driving uphill along <paramref name="drive"/> (the car's forward, or
    /// its backward when reversing).</summary>
    void ApplyHillGravityCompensation(Vector3 drive)
    {
        if (drive.y <= 0f) return;
        Vector3 gravityForce = Physics.gravity * rb.mass;
        float backwardPull = -Vector3.Dot(gravityForce, drive);
        if (backwardPull > 0f)
            rb.AddForce(drive * (backwardPull * hillGravityCompensation * Mathf.Abs(throttleInput)));
    }

    // -------------------------------------------------------
    //  Downforce / stick
    // -------------------------------------------------------

    /// <summary>
    /// Pushes the car toward the surface along -ground normal. Scales with speed
    /// squared (aero), plus a constant stick term (and extra on loops) so the car hugs
    /// dips and stays glued through inverted loop sections.
    /// </summary>
    void ApplyDownforce()
    {
        float speedRatio = Mathf.Clamp01(SpeedMph / maxSpeedMph);
        float activeMax = isDrifting ? driftMaxDownforce : maxDownforce;
        float force = activeMax * speedRatio * speedRatio;

        if (!isDrifting && brakeInput > 0.05f)
            force *= 1f + (brakingDownforceMultiplier - 1f) * brakeInput;

        // Aero downforce (Newtons) along -normal.
        rb.AddForce(-groundNormal * force);

        // Constant stick (acceleration units), extra on loops.
        float stick = groundStickForce + (loopFlag ? loopStickForce : 0f);
        if (stick > 0f)
            rb.AddForce(-groundNormal * stick, ForceMode.Acceleration);
    }

    // -------------------------------------------------------
    //  Drift state
    // -------------------------------------------------------

    /// <summary>Drift = hold Brake (X) with either trigger: Throttle (RT) drifts forward, Reverse
    /// (LT) drifts backward — so a skilled player can chain the two through a quick 180 without
    /// the slide ever breaking. Lowers grip, softens braking, raises downforce and high-speed turn
    /// rate. Releasing X or the trigger exits.</summary>
    void UpdateDriftState()
    {
        isDrifting = Mathf.Abs(throttleInput) > 0.05f && brakeInput > 0.05f;
    }

    // -------------------------------------------------------
    //  Loop flag (for the camera FOV kick)
    // -------------------------------------------------------

    void UpdateLoopFlag()
    {
        bool onLoop = grounded && groundCollider != null && groundCollider.CompareTag(loopTag);

        if (!onLoop)
        {
            loopFlag = false;
            return;
        }

        float uprightDot = Vector3.Dot(transform.up, Vector3.up);
        if (!loopFlag && uprightDot < loopGravityDisableDot)
        {
            loopFlag = true;
            // Rising edge only (guarded by !loopFlag above): fire the one-shot once as the Loop Speed
            // Multiplier engages, at the car (3D).
            AudioManager.PlayLoopBoost(transform.position);
            RemoteCarManager.ReportCarSound(RemoteCarManager.CarSound.LoopBoost, transform.position);
        }
        else if (loopFlag && uprightDot > loopGravityEnableDot) loopFlag = false;
    }

    // -------------------------------------------------------
    //  Turbo / jump / spending
    // -------------------------------------------------------

    void TryActivateTurbo()
    {
        if (turboTimer > 0f) return;
        if (turboCooldownTimer > 0f) return;
        if (!TrySpend(turboItemName)) return;

        turboTimer = turboDuration;
        turboCooldownTimer = turboCooldown + turboDuration;
        AudioManager.PlayTurbo(transform.position);
        RemoteCarManager.ReportCarSound(RemoteCarManager.CarSound.Turbo, transform.position);
        TurboActivated?.Invoke();
    }

    bool TrySpend(string itemName)
    {
        if (string.IsNullOrEmpty(itemName)) return true;
        var inv = PlayerInventory.Instance;
        if (inv == null) return false;
        return inv.Consume(itemName, 1);
    }

    void TryJump()
    {
        // A jump OFF THE GROUND is free; only a MIDAIR jump spends a Jet. With no Jets left the car
        // can still hop off the ground — it just can't jump again until it lands.
        if (!grounded)
        {
            if (jumpRequiresGround) return;
            if (!TrySpend(jetItemName)) return;
        }

        Vector3 vel = rb.linearVelocity;
        float upComponent = Vector3.Dot(vel, transform.up);
        if (upComponent > 0f) vel -= transform.up * upComponent;
        rb.linearVelocity = vel;

        rb.AddForce(transform.up * jumpVelocity, ForceMode.VelocityChange);
        AudioManager.PlayJump(transform.position);
        RemoteCarManager.ReportCarSound(RemoteCarManager.CarSound.Jump, transform.position);
        OnJumped?.Invoke();   // let accessories (JetFlames) react to the jump

        // Shorten the suspension ray for a moment so the hover spring lets go and the jump
        // velocity can carry the car off the ground before the ray re-catches it.
        jumpRayTimer = jumpRayShortenDuration;
    }

    /// <summary>Temporarily shortens the suspension ray (the same brief window a jump uses) so an
    /// external upward pop-up — a DronePissBall hit or a lightning strike — can actually launch the
    /// car into the air instead of being caught and damped by the hover spring. The impulse itself is
    /// applied by the hitting script; this just releases the spring for the launch.</summary>
    public void ShortenSuspensionRayForPopUp()
    {
        jumpRayTimer = jumpRayShortenDuration;
    }

    /// <summary>Lays the rear-tire turbo skid trail for a moment as if a normal Turbo were firing,
    /// WITHOUT granting the turbo speed boost — used by external boosts (e.g. driving through a
    /// BoostGate) so their launch leaves the same marks. Still grounded-only, like a real turbo trail.
    /// Duration defaults to the normal turbo length so it reads just like a real boost.</summary>
    public void TriggerTurboTrail(float duration = -1f)
    {
        float d = duration > 0f ? duration : turboDuration;
        trailKickTimer = Mathf.Max(trailKickTimer, d);
    }

    /// <summary>
    /// True when both triggers are held — the LRA race-abort gesture (L+R+A). Read
    /// straight off the gamepad because Throttle is a single RT-minus-LT axis that
    /// can't distinguish both-held.
    /// </summary>
    bool BothTriggersHeld()
    {
        var gp = Gamepad.current;
        return gp != null
            && gp.leftTrigger.ReadValue() > 0.5f
            && gp.rightTrigger.ReadValue() > 0.5f;
    }

    // -------------------------------------------------------
    //  Air control (orientation + velocity, unchanged in spirit)
    // -------------------------------------------------------

    void ApplyAirBrakeGravity()
    {
        if (brakeInput < 0.05f) return;
        Vector3 extraGravity = Physics.gravity * (airBrakeGravityMultiplier - 1f) * brakeInput;
        rb.AddForce(extraGravity, ForceMode.Acceleration);
    }

    /// <summary>
    /// Extra downward gravity while airborne so the car falls faster and feels less floaty.
    /// Mass-independent (ForceMode.Acceleration) just like world gravity, and additive on top
    /// of it: gravityMultiplier = 2 means a 2x-strength fall. Stacks with the air-brake dive
    /// when braking midair.
    /// </summary>
    void ApplyGravityMultiplier()
    {
        if (gravityMultiplier <= 1f) return;
        Vector3 extraGravity = Physics.gravity * (gravityMultiplier - 1f);
        rb.AddForce(extraGravity, ForceMode.Acceleration);
    }

    /// <summary>
    /// Air resistance while airborne. Exponentially bleeds only the WORLD-horizontal velocity
    /// (x/z), leaving the vertical axis alone so gravity and falling are unaffected — the car
    /// loses its fly-across momentum but still drops at the normal rate.
    /// </summary>
    void ApplyAirDrag()
    {
        if (airDrag <= 0f) return;
        float factor = Mathf.Exp(-airDrag * Time.fixedDeltaTime);
        Vector3 vel = rb.linearVelocity;
        rb.linearVelocity = new Vector3(vel.x * factor, vel.y, vel.z * factor);
    }

    /// <summary>
    /// Manual air rotation on the right stick, available for the whole post-grace airtime — all
    /// three LOCAL axes:
    ///   • up/down         → PITCH around local X;
    ///   • left/right      → YAW around local Y (left = negative, right = positive);
    ///   • left/right + LT → ROLL around local Z (left = positive, right = negative) — holding
    ///     the reverse trigger (Throttle −, default LT; inert while airborne) converts the
    ///     stick's left/right from yaw to roll. RT remains pure throttle.
    /// All are pure orientation changes via MoveRotation — linear velocity is never touched, so
    /// they cannot add speed (air drift re-derives its horizontal basis from the new heading each
    /// step and its rebuild stays lossless). While any input is active the x/z angular velocity is
    /// killed (natural yaw spin kept) so the steered pose holds; with no input the rotation is
    /// left to normal physics.
    /// </summary>
    void ApplyManualAirRotation()
    {
        bool pitching = Mathf.Abs(manualPitchInput) > 0.05f;
        bool stickX   = Mathf.Abs(manualYawInput)   > 0.05f;
        if (!pitching && !stickX) return;

        // Throttle − (default LT — the reverse trigger, inert midair) held past a quarter-pull =
        // the stick's left/right rolls instead of yawing. Reading the Throttle ACTION (not the raw
        // trigger) keeps this rebind-friendly. RT stays pure throttle.
        bool rollMode = throttleInput < -0.25f;

        IsManuallyPitching = true;
        Quaternion rot = rb.rotation;
        if (pitching)
            rot = Quaternion.AngleAxis(manualPitchInput * manualPitchSpeed * Time.fixedDeltaTime, transform.right) * rot;
        if (stickX && !rollMode)
            rot = Quaternion.AngleAxis(manualYawInput * manualYawSpeed * Time.fixedDeltaTime, transform.up) * rot;
        if (stickX && rollMode)   // stick left = roll LEFT = positive local Z (Unity: +Z lifts the car's right side)
            rot = Quaternion.AngleAxis(-manualYawInput * manualRollSpeed * Time.fixedDeltaTime, transform.forward) * rot;
        rb.MoveRotation(rot);
        rb.angularVelocity = Vector3.up * rb.angularVelocity.y;
    }

    /// <summary>
    /// Air drift: a steady side-"wind" that slides the car left/right of its heading while airborne.
    /// Works at ANY orientation — rolled, sideways, even inverted — because it manipulates only the
    /// WORLD-horizontal velocity: steering maps to the world left/right of the heading (matching the
    /// screen even while the car is upside down) and vertical speed is never touched, so the wind
    /// never fights gravity. Only skipped for the odd frame where the nose points almost straight
    /// up/down, where "sideways to the heading" is undefined.
    /// </summary>
    void ApplyAirDrift()
    {
        // Horizontal heading from the car's forward (degenerate only while the nose is near vertical).
        Vector3 forwardAxis = transform.forward; forwardAxis.y = 0f;
        if (forwardAxis.sqrMagnitude < 0.01f) return;
        forwardAxis.Normalize();

        // Drift axis built PERPENDICULAR to that heading by construction — never from the car's
        // tilted right vector. Flattening forward AND right onto the horizontal plane leaves them
        // non-perpendicular whenever pitch and roll combine (launching off an angled track), and
        // splitting/rebuilding the velocity on skewed axes double-counts their overlap — injecting
        // free speed every physics step (the old runaway-speed bug). Crossing with world up gives an
        // exactly-90° horizontal axis (car's right when level), making the rebuild below lossless at
        // every orientation: only the sideways component can change, by the bounded MoveTowards step.
        Vector3 driftAxis = Vector3.Cross(Vector3.up, forwardAxis);

        Vector3 vel = rb.linearVelocity;
        Vector3 horizontalVel = new Vector3(vel.x, 0f, vel.z);

        float forwardSpeed = Vector3.Dot(horizontalVel, forwardAxis);
        float currentDrift = Vector3.Dot(horizontalVel, driftAxis);
        float verticalSpeed = vel.y;

        float targetDrift = steerInput * airDriftSpeed;
        float newDrift = Mathf.MoveTowards(currentDrift, targetDrift, airDriftAcceleration * Time.fixedDeltaTime);

        // Belt-and-braces: the drift step may only ever ADD its own per-step allowance to the
        // horizontal speed. With the orthonormal axes above this never triggers; it guards the
        // runaway class of bug for good. Vertical speed is untouched — drift never fights gravity.
        Vector3 newHorizontal = forwardAxis * forwardSpeed + driftAxis * newDrift;
        float maxSpeed = horizontalVel.magnitude + airDriftAcceleration * Time.fixedDeltaTime;
        if (newHorizontal.sqrMagnitude > maxSpeed * maxSpeed)
            newHorizontal = newHorizontal.normalized * maxSpeed;

        rb.linearVelocity = new Vector3(newHorizontal.x, verticalSpeed, newHorizontal.z);
    }

    // -------------------------------------------------------
    //  Wheel mesh visuals
    // -------------------------------------------------------

    /// <summary>
    /// Keeps each visible wheel pinned to its anchor (the WheelCollider transform,
    /// which is rigid to the body) and spins it by the car's forward speed; the front
    /// wheels also visually steer. The wheels intentionally do NOT chase the ground
    /// contact point — the body hovers at rideHeight, so following the contact would
    /// drop the wheels away from the chassis. Tune rideHeight ≈ wheel radius so the
    /// pinned wheels sit on the road.
    /// </summary>
    void UpdateWheelMeshes()
    {
        if (anchorTransforms == null) return;

        float fwdSpeed = rb != null ? Vector3.Dot(rb.linearVelocity, transform.forward) : 0f;

        for (int i = 0; i < 4; i++)
        {
            Transform mesh = wheelMeshes[i];
            Transform anchor = anchorTransforms[i];
            if (mesh == null || anchor == null) continue;

            // Vertical-only suspension: rest at the hub (when the gap equals rideHeight)
            // and travel up/down with the ground, clamped — while staying locked under
            // the car horizontally. Built from the scalar gap, not a world point, so the
            // wheel reacts to bumps without ever trailing behind at speed.
            float travel = wheelGrounded[i]
                ? Mathf.Clamp(groundDistance[i] - rideHeight, -maxWheelTravel, maxWheelTravel)
                : maxWheelTravel;   // hang at full droop while airborne
            mesh.position = anchor.position - transform.up * travel;

            // Spin around the wheel's local right axis from distance travelled.
            wheelSpinAngle[i] += fwdSpeed * Time.deltaTime * 90f;
            bool front = i < 2;
            float steerVis = front ? smoothedSteer * 25f : 0f;
            mesh.rotation = transform.rotation
                          * Quaternion.Euler(0f, steerVis, 0f)
                          * Quaternion.Euler(wheelSpinAngle[i], 0f, 0f);
        }
    }

    // -------------------------------------------------------
    //  Turbo tire trails
    // -------------------------------------------------------

    /// <summary>Builds a TrailRenderer for each rear tire once at startup. They live as children of
    /// the car (so they clean up with it) but lay their marks in WORLD space, and start switched off —
    /// <see cref="UpdateTurboTrails"/> turns them on only while the turbo is firing on the ground.</summary>
    void SetUpTurboTrails()
    {
        if (!turboTrails) return;

        // One shared, alpha-blended, vertex-coloured material (no texture needed). The per-vertex
        // colour comes from the gradient below, so the trail fades out along its length.
        Material mat = turboTrailMaterial != null
            ? turboTrailMaterial
            : new Material(Shader.Find("Sprites/Default"));

        trailRL = CreateTireTrail("TurboTrailRL", mat);
        trailRR = CreateTireTrail("TurboTrailRR", mat);
    }

    TrailRenderer CreateTireTrail(string name, Material mat)
    {
        var go = new GameObject(name);
        go.transform.SetParent(transform, false);

        var tr = go.AddComponent<TrailRenderer>();
        tr.time = Mathf.Max(0.01f, turboTrailTime);        // seconds a mark lingers before it's gone
        tr.startWidth = turboTrailWidth;
        tr.endWidth = turboTrailWidth * 0.6f;
        tr.minVertexDistance = 0.05f;
        tr.numCornerVertices = 2;
        tr.numCapVertices = 2;
        tr.autodestruct = false;
        tr.emitting = false;                               // off until the turbo fires
        tr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        tr.receiveShadows = false;
        tr.material = mat;

        // Solid at the tire, fading to transparent at the tail over the trail's lifetime.
        var grad = new Gradient();
        grad.SetKeys(
            new[] { new GradientColorKey(turboTrailColor, 0f), new GradientColorKey(turboTrailColor, 1f) },
            new[] { new GradientAlphaKey(turboTrailColor.a, 0f), new GradientAlphaKey(0f, 1f) });
        tr.colorGradient = grad;

        return tr;
    }

    /// <summary>Each frame, pins each rear trail to that wheel's ground-contact point and emits only
    /// while the turbo is active AND the wheel is grounded — so marks are laid on the track, never in
    /// the air. When the turbo (or ground contact) ends, emitting stops and the existing mark fades
    /// over Turbo Trail Time. The trail is cut at the start of a real jump so landing doesn't streak a
    /// line back to the take-off point.</summary>
    void UpdateTurboTrails()
    {
        if (!turboTrails) return;

        if (trailKickTimer > 0f) trailKickTimer -= Time.deltaTime;

        if (IsAirborne && !trailsWereAirborne)
        {
            if (trailRL != null) trailRL.Clear();
            if (trailRR != null) trailRR.Clear();
        }
        trailsWereAirborne = IsAirborne;

        bool emitL = UpdateOneTrail(trailRL, 2);   // rear-left  wheel index
        bool emitR = UpdateOneTrail(trailRR, 3);   // rear-right wheel index
        TurboTrailsActive = emitL || emitR;        // replicated so remote puppets mirror the trail
    }

    bool UpdateOneTrail(TrailRenderer tr, int wheelIndex)
    {
        if (tr == null) return false;

        // Emit only while "boosting" — a real turbo, an external boost's trail kick (BoostGate), or
        // the loop speed-multiplier state (IsLoopGravityCut, the same flag that drives the loop FOV
        // kick) — AND this rear wheel is on the ground. The loop term is read-only / purely visual
        // here; the loop multiplier itself lives in the drive code and is unaffected.
        bool emit = (IsTurboActive || trailKickTimer > 0f || IsLoopGravityCut) && wheelGrounded[wheelIndex];

        // Keep the emitter parked on the contact point while it's drawing. Left in place when not
        // emitting so a one-frame bump doesn't smear a line to a far-away point on the next contact.
        if (emit)
        {
            Transform a = anchorTransforms[wheelIndex];
            if (a != null)
                tr.transform.position = a.position
                                      - transform.up * (groundDistance[wheelIndex] - turboTrailHeightOffset);
        }

        tr.emitting = emit;
        return emit;
    }

    // -------------------------------------------------------
    //  Tuning gizmos
    // -------------------------------------------------------

    /// <summary>
    /// Draws the four suspension probes so they can be tuned in the Scene view.
    /// Per ray: the full probe line (green = hit this frame, orange = miss / edit mode),
    /// a cyan wire sphere at the target ride height, and a solid sphere at the live
    /// contact point while playing. A yellow line from the car shows the averaged
    /// ground normal that orientation aligns to.
    /// </summary>
    void OnDrawGizmos()
    {
        Vector3 down = -transform.up;

        for (int i = 0; i < 4; i++)
        {
            Transform a = GizmoAnchor(i);
            if (a == null) continue;

            Vector3 origin = a.position;
            bool hit = Application.isPlaying
                    && wheelGrounded != null && i < wheelGrounded.Length && wheelGrounded[i];

            // Full probe length.
            Gizmos.color = hit ? Color.green : new Color(1f, 0.5f, 0f);
            Gizmos.DrawLine(origin, origin + down * suspensionRayLength);

            // Where the wheel should float (ride height) along the probe.
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(origin + down * rideHeight, 0.08f);

            // Live contact point while playing — rebuilt from the CURRENT hub so it
            // stays directly under the wheel instead of trailing behind at speed.
            if (hit && groundDistance != null && i < groundDistance.Length)
            {
                Gizmos.color = Color.green;
                Gizmos.DrawSphere(origin + down * groundDistance[i], 0.1f);
            }
        }

        // Averaged ground normal the body aligns to (play mode, when grounded).
        if (Application.isPlaying && grounded)
        {
            Gizmos.color = Color.yellow;
            Gizmos.DrawLine(transform.position, transform.position + groundNormal * 2f);
        }
    }

    /// <summary>Anchor transform for gizmos — uses the cached one while playing, and
    /// falls back to the serialized WheelCollider's transform in the editor.</summary>
    Transform GizmoAnchor(int i)
    {
        // Bounds-checked: OnDrawGizmos can run after a live script recompile, before
        // Start has (re)sized this array, so never assume it's the expected length.
        if (anchorTransforms != null && i < anchorTransforms.Length && anchorTransforms[i] != null)
            return anchorTransforms[i];

        WheelCollider wc = i == 0 ? wheelFL : i == 1 ? wheelFR : i == 2 ? wheelRL : wheelRR;
        return wc != null ? wc.transform : null;
    }
}
