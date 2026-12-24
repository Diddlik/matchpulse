using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>Sends a state to a WLED controller and reads its current state; the HTTP details live in the implementation.</summary>
public interface IWledTransport
{
    /// <summary>Sends <paramref name="state"/> to <c>/json/state</c>; throws when the controller answers with an error status.</summary>
    Task SendAsync(JsonObject state, CancellationToken cancellationToken);

    /// <summary>Reads the controller's state from <c>/json/state</c>; null when it answers with JSON null.</summary>
    Task<WledState?> ReadStateAsync(CancellationToken cancellationToken);

    /// <summary>Reads <c>/json/state</c> as it is, with the segment borders and every other field <see cref="WledState"/>
    /// does not carry: the sector layout replaces the segments, so the whole state has to come back after it.</summary>
    Task<JsonNode?> ReadRawStateAsync(CancellationToken cancellationToken);

    /// <summary>Reads <c>/json/info</c>, the controller's name, version and hardware (LED count and segment limit).</summary>
    Task<JsonNode?> ReadInfoAsync(CancellationToken cancellationToken);
}