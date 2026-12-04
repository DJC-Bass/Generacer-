using System;
using UnityEngine;

/// <summary>
/// One driver's set of portrait animations for the top-left character box (see
/// <see cref="CharacterPortraitHUD"/>). Make one per character (Create → Generacer → Portrait Character),
/// keep it in <c>Assets/Resources/Portraits/</c> so the HUD can find it, list the car(s) it drives, and
/// drop the character's animation clips into the slots.
///
/// The clips are ordinary Animation-window clips. A clip made by dragging sprite frames into the Scene
/// (which keys a SpriteRenderer's sprite) works, and so does one recorded on a UI Image. Every slot is
/// optional: an empty slot falls back to the next sensible thing (usually Idle), so art can arrive one
/// animation at a time.
///
/// The slots are grouped by TIER, which decides what shows when several apply: Tier 3 (environmental)
/// covers Tier 2 (input), which covers Tier 1 (idle), and within a tier the newest animation covers the
/// others. A one-shot that gets covered is dropped; anything that lasts (a loop, a sequence) carries on
/// underneath and comes back once uncovered. No Animator Controller to wire.
/// </summary>
[CreateAssetMenu(fileName = "New Portrait Character", menuName = "Generacer/Portrait Character")]
public class PortraitCharacter : ScriptableObject
{
    /// <summary>A one-shot reaction: a clip plus how long the reaction holds the box.</summary>
    [Serializable]
    public class Reaction
    {
        [Tooltip("The reaction's animation. Empty = this reaction is skipped and the portrait carries on.")]
        public AnimationClip clip;

        [Tooltip("How long the reaction holds the box, in seconds. 0 = the clip's own length. A clip " +
                 "shorter than this loops if its Loop Time is ticked, otherwise it holds its last frame.")]
        public float duration;

        public Reaction(float duration) { this.duration = duration; }

        public bool HasClip => clip != null;

        /// <summary>Seconds the reaction lasts: the set duration, else the clip's length.</summary>
        public float Length => duration > 0f ? duration : (clip != null ? clip.length : 0f);
    }

    [Header("Who")]
    [Tooltip("Car names exactly as the Car Selection screen lists them (e.g. GEORGE). Driving one of these " +
             "cars shows this character.")]
    public string[] carNames = { };

    [Tooltip("Shown for any car that has no character of its own yet. Tick it on exactly one character.")]
    public bool fallback;

    [Header("Framing")]
    [Tooltip("1 = the Idle's first frame is exactly as tall as the box's inner square. Every frame stands on " +
             "the box's floor (its bottom-centre on the inner square's bottom-centre) at that same scale, so " +
             "raising this grows the character up and out to the sides, never down through the bottom. " +
             "Anything bigger than the box spills out over it (it is never clipped). Live in Play mode.")]
    public float size = 1f;

    [Tooltip("Nudges the character from where it stands (the bottom-centre of the box's inner square), in " +
             "HUD reference pixels (1920×1080). +x right, +y up. Live in Play mode.")]
    public Vector2 offset = Vector2.zero;

    // =====================================================================
    //  TIER 1 — IDLE. Covered by every other tier.
    // =====================================================================

    [Header("Tier 1 (idle): Grounded idle")]
    [Tooltip("Plays once on the way back into the Idle loop from anything else on screen (a drift, a " +
             "reaction, landing, leaving limit break), then Idle takes over. Not played at the start or " +
             "after a blink. Empty = straight back to Idle.")]
    public AnimationClip idleTransition;

    [Tooltip("Looping idle while driving on the ground. A single-frame clip is fine.")]
    public AnimationClip idle;

    [Tooltip("Plays once at random moments while idling on the ground.")]
    public AnimationClip blink;

    [Tooltip("Shortest gap between blinks, in seconds of grounded idle time.")]
    public float blinkIntervalMin = 1f;

    [Tooltip("Longest gap between blinks. The default 1–3 s averages one blink every 2 s.")]
    public float blinkIntervalMax = 3f;

    [Header("Tier 1 (idle): Airborne")]
    [Tooltip("Plays once as the car leaves the ground, then Airborne takes over. If something cuts in " +
             "before it finishes, it starts over afterwards (if the car is still in the air). A Jump " +
             "animation stands in for it. Empty = straight to Airborne.")]
    public AnimationClip airborneStart;

    [Tooltip("Loops while the car is airborne. Empty = Airborne Start's last frame holds (and with no " +
             "Airborne Start either, the grounded idle, without blinks).")]
    public AnimationClip airborne;

    [Tooltip("Plays once as the car lands, if the airborne animation was on screen at touchdown (not when " +
             "a higher tier was covering it). Anything that cuts in drops it. " +
             "Empty = straight back to the ground animations.")]
    public AnimationClip airborneEnd;

    // =====================================================================
    //  TIER 2 — INPUT. Covers tier 1; covered by tier 3 and by any newer tier-2 animation.
    // =====================================================================

    [Header("Tier 2 (input): Drifting hard (on the ground, stick fully over while drifting)")]
    [Tooltip("Plays once as the stick reaches full LEFT during a drift, then Hold takes over. Empty = straight to Hold.")]
    public AnimationClip driftLeftTransition;
    [Tooltip("Loops while the stick stays at full left. Empty = the transition's last frame holds.")]
    public AnimationClip driftLeftHold;
    [Tooltip("Plays once as the stick reaches full RIGHT during a drift, then Hold takes over. Empty = straight to Hold.")]
    public AnimationClip driftRightTransition;
    [Tooltip("Loops while the stick stays at full right. Empty = the transition's last frame holds.")]
    public AnimationClip driftRightHold;

    [Header("Tier 2 (input): Turbo (Transition > Loop > End)")]
    [Tooltip("Plays once the moment the player fires a turbo. Every turbo starts the whole sequence over " +
             "from here. Empty = the sequence starts at the Loop.")]
    public AnimationClip turboTransition;

    [Tooltip("Loops after the Transition for as long as the car's turbo is active, however long that turbo " +
             "lasts. Empty = the Transition goes straight to End.")]
    public AnimationClip turboLoop;

    [Tooltip("Plays once when the turbo runs out, ending the sequence. Empty = the sequence ends after the Loop.")]
    public AnimationClip turboEnd;

    [Header("Tier 2 (input): LRA, both tiers (Transition > Loop > End)")]
    [Tooltip("Plays once the moment the player starts holding L + R + A (the LRA bar appears), Premium or not. " +
             "Every new hold starts the sequence over from here. Its time counts toward the bar (1 s by " +
             "default). Empty = the sequence starts at the Loop.")]
    public AnimationClip lraTransition;

    [Tooltip("Loops after the Transition for as long as the LRA bar keeps filling. If the bar fills, the player " +
             "leaves the track and the sequence just stops (no End). Empty = the Transition's last frame holds " +
             "while the bar fills.")]
    public AnimationClip lraLoop;

    [Tooltip("Plays once if the player lets go before the bar fills, ending the sequence. Never plays when the " +
             "LRA goes through. Empty = the sequence ends on letting go.")]
    public AnimationClip lraEnd;

    [Header("Tier 2 (input): Jump (one-shot)")]
    [Tooltip("Plays once each time the car jumps: a hop off the ground or a midair Jet jump. It stands in " +
             "for Airborne Start, so once it ends with the car off the ground the Airborne loop follows " +
             "directly (and Airborne End on landing). A jump made while a tier-3 animation is on screen is " +
             "skipped. Duration 0 = the clip's length.")]
    public Reaction jump = new Reaction(0f);

    // =====================================================================
    //  TIER 3 — ENVIRONMENTAL. Covers everything below; covered only by a newer tier-3 animation.
    // =====================================================================

    [Header("Tier 3 (environmental): Limit break (past the speed barrier)")]
    [Tooltip("Plays once as the car breaks the speed barrier, then Limit Break takes over. Plays again only " +
             "after the car drops back under the barrier and breaks it again. Empty = straight to Limit Break.")]
    public AnimationClip limitBreakTransition;

    [Tooltip("Loops while the car stays past the speed barrier, over everything in tiers 1 and 2 (airborne " +
             "included). Empty = the transition's last frame holds (and with no transition either, limit " +
             "break shows nothing).")]
    public AnimationClip limitBreak;

    [Header("Tier 3 (environmental): Boulder hit (Start > Loop > End)")]
    [Tooltip("Plays once the moment a lava boulder hits the car. Every hit starts the whole sequence over " +
             "from here. Empty = the sequence starts at the Loop.")]
    public AnimationClip boulderHitStart;

    [Tooltip("Loops after Start for as long as the camera has stopped following the car's rotation " +
             "(the camera's Boulder Hit Hold: an airborne hit, until its time is up or the car lands). A hit " +
             "on the ground doesn't hold the camera, so that goes straight from Start to End. " +
             "Empty = Start goes straight to End.")]
    public AnimationClip boulderHitLoop;

    [Tooltip("Plays once when the camera follows the car again, ending the sequence. " +
             "Empty = the sequence ends after the Loop.")]
    public AnimationClip boulderHitEnd;

    [Header("Tier 3 (environmental): Hits and money (one-shots)")]
    [Tooltip("Plays once when lightning strikes the car.")]
    public Reaction lightningHit = new Reaction(2f);

    [Tooltip("Plays once each time a drone projectile actually knocks the car (the pop-up). Not for a shot the " +
             "Shield blocks, nor one landing in the immunity window after a previous drone hit. " +
             "Duration 0 = the clip's length.")]
    public Reaction droneHit = new Reaction(0f);

    [Tooltip("Plays once each time the player earns credits.")]
    public Reaction moneyGet = new Reaction(0.5f);

    /// <summary>True if any part of the boulder-hit sequence has art.</summary>
    public bool HasBoulderHit => boulderHitStart != null || boulderHitLoop != null || boulderHitEnd != null;

    /// <summary>True if any part of the turbo sequence has art.</summary>
    public bool HasTurbo => turboTransition != null || turboLoop != null || turboEnd != null;

    /// <summary>True if any part of the LRA sequence has art.</summary>
    public bool HasLra => lraTransition != null || lraLoop != null || lraEnd != null;

    /// <summary>True if <paramref name="carName"/> is one of this character's cars (case-insensitive).</summary>
    public bool Drives(string carName)
    {
        if (string.IsNullOrEmpty(carName) || carNames == null) return false;
        foreach (var n in carNames)
            if (!string.IsNullOrEmpty(n) && string.Equals(n.Trim(), carName.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    void OnValidate()
    {
        if (blinkIntervalMin < 0.1f) blinkIntervalMin = 0.1f;
        if (blinkIntervalMax < blinkIntervalMin) blinkIntervalMax = blinkIntervalMin;
        if (size < 0.05f) size = 0.05f;
    }
}
