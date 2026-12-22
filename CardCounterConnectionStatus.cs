namespace GDIT.CardCounter.Contracts;

/// <summary>State of the communication link between GDIT.CardCounter.Service and the physical hardware.</summary>
public enum CardCounterConnectionStatus
{
    /// <summary>No hardware link.</summary>
    Disconnected = 0,

    /// <summary>The hardware link is being opened.</summary>
    Connecting,

    /// <summary>The hardware link is open and healthy.</summary>
    Connected,

    /// <summary>The hardware link failed.</summary>
    Faulted,

    /// <summary>Only for a single device: the configuration does not use it (for example no safety controller).</summary>
    NotConfigured
}

/// <summary>
/// The state of one part of the machine (the main controller, barcode reader, RFID reader or output tray), as the
/// controller reports it when asked for its status. The numbers are the controller's codes.
/// </summary>
public enum CardCounterSubsystemStatus
{
    /// <summary>Off, stalled or not responding.</summary>
    Off = 0,

    /// <summary>On and idle.</summary>
    StandBy = 1,

    /// <summary>Connecting.</summary>
    Connect = 2,

    /// <summary>Running.</summary>
    Run = 3,

    /// <summary>Being configured.</summary>
    Configure = 4,

    /// <summary>In error.</summary>
    Error = 5
}

/// <summary>The devices inside the card counter that the service talks to.</summary>
public enum HardwareDevice
{
    /// <summary>The card counter's controller (serial port).</summary>
    Controller = 0,

    /// <summary>The safety controller (network).</summary>
    SafetyController
}
