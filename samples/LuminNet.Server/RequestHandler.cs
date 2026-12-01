namespace Samples.Protocols;

internal static class RequestHandler
{
    public static void LogRequest(Request message) => Console.WriteLine($"Message {message.ID}");

    public static void Query(Request request, Response response)
        => response.ID = request.ID + 1000;
}
