namespace MatchPulse;

/// <summary>
/// The Player's own status in a REDSEC Match, as MatchPulse last confirmed it: the Match's id, the confirmed armour
/// plate count (0-2, null while it is not known), the confirmed health level
/// (<c>full</c>, <c>middle</c> or <c>critical</c> as in <see cref="MatchDetector.HealthStep"/>, null while it is not
/// known) and whether the Player is dead. It is reported only when it changes, never as a Game Event: the public JSON
/// contract (<see cref="GameEvent"/>, webhooks, scripts, MQTT) stays as it is.
/// </summary>
/// <param name="MatchId">The Match the state belongs to.</param>
/// <param name="Plates">The confirmed armour plate count, or null while no value is known.</param>
/// <param name="Health">The confirmed health level, or null while no level is known.</param>
/// <param name="Dead">The Player is eliminated and spectating; it stays until a value is read again.</param>
internal sealed record PlayerState(string MatchId, int? Plates, string? Health, bool Dead)
{
    /// <summary>True when neither plates nor health is known and the Player is not dead (for example when a pre-bar
    /// reading is withdrawn once the HUD layout locks in).</summary>
    internal bool IsUnknown => Plates is null && Health is null && !Dead;
}

/// <summary>
/// An Event Sink that also shows the Player's state. <see cref="EventDispatcher"/> sends the state only to such sinks
/// and keeps the last one for sinks that replace it during a Match; the state travels in the same queue as the Game
/// Events, so it reaches a sink in the order it was confirmed.
/// </summary>
internal interface IPlayerStateSink
{
    Task SendStateAsync(PlayerState state, CancellationToken cancellationToken);
}
