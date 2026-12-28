namespace Kd8608.Core;

/// <param name="Mac">True for the MAC table (PIB), false for the 6LoWPAN table (IB).</param>
/// <param name="Default">Default in the programming guide; null when the register can only be read.</param>
public sealed record Register(string Group, string What, string Why, string Name, bool Mac, uint Id, string Unit, long? Default, long Min, long Max, long[]? Only = null)
{
    public bool Editable => Default != null;
    public bool Accepts(long v) => Editable && v >= Min && v <= Max && (Only == null || Only.Contains(v));
    public string Range => Only != null ? string.Join(" or ", Only) : $"{Min} to {Max}";
}

public static class Registers
{
    const string T = "Timing", R = "Routing", L = "Link quality", A = "Line access", S = "Security and identity";
    /// <summary>Only hybrid modems, with radio next to the power line, have these two groups.</summary>
    public const string Radio = "Radio", RadioTiming = "Radio timing";
    public const string Hopping = "macHoppingEnabled_RF", SendingTime = "macDutyCycleLimit_RF", RadioBeacons = "macBeaconRandomizationWindowLength_RF";

    public const uint PanId = 0x50, ShortAddress = 0x53, NeighbourTable = 0x010A, LineNeighbours = 0x0120, RadioNeighbours = 0x021D, ExtendedAddress = 0x0100FFF1;
    public const ushort RoutingTable = 0x0C, KeyControl = 0xFF00;

    /// <summary>Names, ranges and defaults follow PG-KD01, sections 5.24 and 5.27.
    /// The guide gives radio values 4 bytes, but real modems hold 2. Writes use the size the modem reports.</summary>
    public static readonly Register[] All =
    [
        new(T, "Longest trip across the network", "Most seconds a packet should need between any two nodes.", "adpNetTraversalTime", false, 0x11, "s", 75, 0, 3600),
        new(T, "Wait for a route reply", "Keep it close to the longest trip time.", "adpRREPWait", false, 0x06, "s", 75, 0, 3600),
        new(T, "Give up joining after", "At least twice the longest trip time.", "adpMaxJoinWaitTime", false, 0x20, "s", 150, 0, 7200),
        new(T, "Remember a broadcast for", "Stops repeats. At least twice the longest trip time.", "adpBroadcastLogTableEntryTTL", false, 0x02, "s", 150, 0, 65535),
        new(T, "Keep a route for", "How long an entry stays in the routing table.", "adpRoutingTableEntryTTL", false, 0x12, "s", 3600, 0, 262143),
        new(T, "Spread beacons over", "Nodes answer a scan at random moments inside this window.", "macBeaconRandomizationWindowLength", true, 0x0111, "s", 12, 1, 254),
        new(R, "Most hops allowed", "Longest chain of nodes a route may use.", "adpMaxHops", false, 0x0F, "hops", 15, 1, 15),
        new(R, "Extra route requests", "Repeats when nobody answers a route request.", "adpRREQRetries", false, 0x18, "", 0, 0, 255),
        new(R, "How routes are scored", "15 is the composite score.", "adpMetricType", false, 0x03, "", 15, 0, 15),
        new(L, "Unreliable below", "Links under this count as unreliable when routes are scored.", "adpLowLQIValue", false, 0x04, "LQI", 0, 0, 255),
        new(L, "Reliable above", "Links over this count as reliable.", "adpHighLQIValue", false, 0x05, "LQI", 255, 0, 255),
        new(L, "Weak link below", "52 is a signal 3 dB above the noise.", "adpWeakLQIValue", false, 0x1A, "LQI", 52, 0, 255),
        new(A, "Longest backoff", "Upper limit of the random wait before sending.", "macMaxBE", true, 0x47, "", 5, 0, 20),
        new(A, "Shortest backoff", "Starting point of the random wait before sending.", "macMinBE", true, 0x4F, "", 3, 0, 20),
        new(A, "Tries to get the line", "How often it retries when the line is busy.", "macMaxCSMABackoffs", true, 0x4E, "", 50, 0, 255),
        new(A, "Resends per frame", "Most times a frame is sent again.", "macMaxFrameRetries", true, 0x59, "", 5, 0, 10),
        new(A, "Fairness limit", "Failed tries before the wait drops back to the shortest.", "macCSMAFairnessLimit", true, 0x010C, "", 25, 0, 255),
        new(S, "Encryption level", "5 encrypts and signs frames. 0 turns that off.", "adpSecurityLevel", false, 0x00, "", 5, 0, 5, [0, 5]),
        new(S, "MAC security", "1 is on.", "macSecurityEnabled", true, 0x5D, "", 1, 0, 1),
        new(S, "MAC address", "Lives in the device table in flash.", "devExtendedAddress", true, ExtendedAddress, "", null, 0, 0),
        new(Radio, "Frequency hopping", "1 moves between channels. 0 stays on one. Use the same on every modem.", Hopping, true, 0x022B, "", 0, 0, 1),
        new(Radio, "Channel", "Used for scanning and for sending. Which numbers are allowed depends on the band.", "macChannelNumber_RF", true, 0x021F, "", 29, 1, 128),
        new(Radio, "Frequency band", "Band number from IEEE 802.15.4.", "macFrequencyBand_RF", true, 0x0225, "", 4, 0, 31),
        new(Radio, "Operating mode", "Mode number from IEEE 802.15.4, clause 19.3.", "macOperatingMode_RF", true, 0x021E, "", 1, 1, 6),
        new(Radio, "Turn sending power down by", "Applies to everything sent by radio.", "macTransmitAtten_RF", true, 0x0226, "dB", 0, 0, 64),
        new(Radio, "Lower power above", "The other side hears this modem well enough. 255 turns this off.", "macAdaptivePowerHighBound_RF", true, 0x0228, "LQI", 104, 0, 255),
        new(Radio, "Raise power below", "Keep it at least 20 dB under “Lower power above”. 0 turns this off.", "macAdaptivePowerLowBound_RF", true, 0x0229, "LQI", 0, 0, 255),
        new(Radio, "Largest power step", "Most the power changes at once.", "macAdaptivePowerStep_RF", true, 0x0227, "dB", 3, 1, 15),
        new(Radio, "Sending time used", "Share of the allowed sending time that is used up.", "macDutyCycleUsage_RF", true, 0x0220, "%", null, 0, 0),
        new(Radio, "Sending time allowed", "Within each measuring period. Local radio rules may set this.", SendingTime, true, 0x0222, "s", 90, 1, 65535),
        new(Radio, "Measuring period", "The time over which sending is added up.", "macDutyCyclePeriod_RF", true, 0x0221, "s", 3600, 1, 65535),
        new(Radio, "Stop sending at", "Share of the allowed sending time at which the radio goes quiet.", "macDutyCycleThreshold_RF", true, 0x0223, "%", 90, 1, 100),
        new(RadioTiming, "Longest backoff", "Upper limit of the random wait before sending.", "macMaxBE_RF", true, 0x0201, "", 5, 3, 8),
        new(RadioTiming, "Shortest backoff", "Starting point of the random wait. Not more than the longest.", "macMinBE_RF", true, 0x0204, "", 3, 0, 8),
        new(RadioTiming, "Tries to get the channel", "How often it retries when the channel is busy.", "macMaxCSMABackoffs_RF", true, 0x0202, "", 4, 0, 5),
        new(RadioTiming, "Retries after a busy check", "New attempts after the channel check failed.", "macMaxCcaAttemptsRetries_RF", true, 0x0232, "", 15, 0, 255),
        new(RadioTiming, "Shortest gap between messages", "Between two messages from this modem in one channel.", "macMinInterTxInterval_RF", true, 0x0233, "ms", 0, 0, 8192),
        new(RadioTiming, "First wait before a resend", "How long until a frame is sent again.", "macInitialRetryTime_RF", true, 0x0234, "ms", 50, 1, 500),
        new(RadioTiming, "Longest wait before a resend", "The wait never grows beyond this.", "macMaximumRetryTime_RF", true, 0x0235, "ms", 1000, 1, 5000),
        new(RadioTiming, "Spread beacons over", "Use the same on every modem in the network.", RadioBeacons, true, 0x0230, "ms", 12000, 1, 65535),
        new(RadioTiming, "Listen longer in a scan", "Extra time after the beacon window ends.", "macAdditionalChannelScanTime_RF", true, 0x0231, "ms", 50, 0, 255),
        new(RadioTiming, "Time between broadcasts", "More than twice the broadcast slot.", "macBroadcastIntervalDuration_RF", true, 0x022C, "ms", 400, 100, 4000),
        new(RadioTiming, "Broadcast slot", "Length of one slot for messages to all.", "macBroadcastSlotDuration_RF", true, 0x022D, "ms", 100, 15, 255),
        new(RadioTiming, "Single-node slot", "Length of one slot for messages to one node.", "macUnicastSlotDuration_RF", true, 0x022E, "ms", 100, 15, 255),
        new(RadioTiming, "Guard time", "Spare time around a change of channel.", "macMinGuardTime_RF", true, 0x023A, "ms", 2, 0, 255),
    ];

    public static Register Find(string name) => All.FirstOrDefault(r => r.Name == name) ?? throw new ModemException("Unknown register.");

    public static MipFrame ReadRequest(bool mac, uint id, int index, byte handle) => mac
        ? new(Mid.GetPib, handle, [.. Bytes.U32(id), .. Bytes.U16(index)])
        : new(Mid.GetIb, handle, [.. Bytes.U16((int)id), .. Bytes.U16(index)]);

    public static MipFrame WriteRequest(bool mac, uint id, int index, byte[] data, byte handle) => mac
        ? new(Mid.SetPib, handle, [.. Bytes.U32(id), .. Bytes.U16(index), .. Bytes.U16(data.Length), .. data])
        : new(Mid.SetIb, handle, [.. Bytes.U16((int)id), .. Bytes.U16(index), .. Bytes.U16(data.Length), .. data]);

    /// <summary>Reply body: status, then length and data when the status is 0.</summary>
    public static (int Status, byte[] Data) ParseRead(byte[] body)
    {
        if (body.Length == 0) return (0xFF, []);
        if (body[0] != 0 || body.Length < 3) return (body[0], []);
        var n = Math.Min(Bytes.U16(body, 1), body.Length - 3);
        return (0, body[3..(3 + n)]);
    }

    public static string StatusText(bool mac, int status) => (mac, status) switch
    {
        (_, 0) => "Success",
        (true, 1) or (false, 0xF0) => "This firmware does not have that register.",
        (true, 2) or (false, 0xF1) => "There is no entry at that index.",
        (false, 0xF2) => "The modem rejected that value.",
        (false, 0xF3) => "That register can only be read.",
        (false, 0xF4) => "The entry at that index is empty.",
        _ => $"The modem answered with status 0x{status:x2}.",
    };
}
