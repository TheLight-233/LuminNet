using Samples;

internal static class AddHandler
{
    public static void Handle(in Add request, ref int reply)
        => reply = request.A + request.B;
}
