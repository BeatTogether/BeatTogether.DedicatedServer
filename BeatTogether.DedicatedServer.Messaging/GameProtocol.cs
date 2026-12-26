using System;
using System.Linq;

namespace BeatTogether.DedicatedServer.Messaging
{
    public enum WireFormat { V1_47, V1_42, V1_40 }

    public static class GameProtocol
    {
        // CompatibilityVersion.Get() from PC and Quest 1.47.0_38915. Protocol number 9
        // alone does not distinguish this schema from 1.45.3.
        public const string CompatibilityVersion = "B745A8A9";

        // The master supplies the game version with the pending player session.
        // Only 1.40.8 omits the compatibility field entirely. For 1.42 use the
        // client's own eight-digit hex value, excluding the known 1.45.3 and 1.47 layouts.
        public static WireFormat? GetFormat(Version version, string? compatibility) => version switch
        {
            { Major: 1, Minor: 40, Build: 8 } when compatibility == null => WireFormat.V1_40,
            { Major: 1, Minor: 42, Build: 0 or 2 }
                when compatibility is { Length: 8 } && compatibility.All(Uri.IsHexDigit)
                    && !compatibility.Equals(CompatibilityVersion, StringComparison.OrdinalIgnoreCase)
                    && !compatibility.Equals("A31AF687", StringComparison.OrdinalIgnoreCase) => WireFormat.V1_42,
            { Major: 1, Minor: 47, Build: 0 } when compatibility == CompatibilityVersion => WireFormat.V1_47,
            _ => null
        };
    }
}
