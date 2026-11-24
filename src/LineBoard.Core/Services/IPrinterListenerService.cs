namespace LineBoard.Core.Services;

public interface IPrinterListenerService
{
    event Action? OnOrderArrived;

    /// <summary>True once the socket is actually bound and accepting.</summary>
    bool IsListening { get; }

    /// <summary>Why the listener is down, if it is. Null while healthy.</summary>
    string? LastError { get; }

    /// <summary>Whether Start() was ever asked for. An un-started listener is not a fault.</summary>
    bool IsStartRequested { get; }

    /// <summary>When a ticket last arrived (UTC), and how many were dropped as unparseable.</summary>
    DateTime? LastTicketUtc { get; }
    int DroppedTickets { get; }
    void Start();
    void Stop();

    /// <summary>Stop the current listener and start a fresh one (e.g. after the port/address setting changes).</summary>
    void Restart();
}
