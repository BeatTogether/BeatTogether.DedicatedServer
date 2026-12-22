namespace BeatTogether.DedicatedServer.Messaging
{
    public static class GameProtocol
    {
        // CompatibilityVersion.Get() from PC and Quest 1.47.0_38915. Protocol number 9
        // alone does not distinguish this schema from 1.45.3.
        public const string CompatibilityVersion = "B745A8A9";
    }
}
