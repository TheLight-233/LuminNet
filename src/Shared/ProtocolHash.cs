namespace LuminNet.Protocol;

internal static class ProtocolHash
{
    internal static int Message(string name) => Compute(name);
    internal static int Request(string request, string response) => Compute(request + "\u2192" + response);
    internal static int Response(string name) => Compute("\u2190" + name);

    private static int Compute(string text)
    {
        unchecked
        {
            int hash = 5381;
            foreach (char c in text) hash = ((hash << 5) + hash) ^ c;
            return hash & int.MaxValue;
        }
    }
}
