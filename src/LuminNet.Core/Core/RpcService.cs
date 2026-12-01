using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LuminThread;

namespace LuminNet;

/// <summary>Generates a one-way send for this message and dispatches it to a static Handle method.</summary>
public interface IMessage { }

/// <summary>Associates a standalone request with its reply type for generated clients and static handlers.</summary>
public interface IRpc<TResponse> { }

/// <summary>Declare ordinary methods on an interface inheriting this marker to generate a typed client and server binding.</summary>
public interface IRpcService { }

/// <summary>Immutable dispatch table bound to a listener, or to the receiving end of a client connection.</summary>
public sealed class RpcService
{
    private readonly (int Code, LuminNetDispatchHandler? Handle)[] _routes;
    private readonly int _mask;

    public RpcService(params (int Code, LuminNetDispatchHandler Handle)[] routes)
    {
        int size = 1;
        while (size < (long)routes.Length * 2) size = checked(size * 2);
        _routes = new (int, LuminNetDispatchHandler?)[size];
        _mask = size - 1;
        foreach (var route in routes)
        {
            if (route.Handle == null) throw new ArgumentNullException(nameof(routes));
            ref var slot = ref Find(route.Code);
            if (slot.Handle != null) throw new ArgumentException($"Duplicate RPC operation {route.Code}.", nameof(routes));
            slot = route;
        }
    }

    public static RpcService Combine(params RpcService[] services)
    {
        var routes = new List<(int, LuminNetDispatchHandler)>();
        foreach (var service in services)
            foreach (var route in service._routes)
                if (route.Handle != null) routes.Add((route.Code, route.Handle));
        return new RpcService(routes.ToArray());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref (int Code, LuminNetDispatchHandler? Handle) Find(int code)
    {
        int index = code & _mask;
        ref var first = ref MemoryMarshal.GetReference(_routes.AsSpan());
        while (true)
        {
            ref var slot = ref Unsafe.Add(ref first, index);
            if (slot.Handle == null || slot.Code == code) return ref slot;
            index = (index + 1) & _mask;
        }
    }

    internal LuminTask Dispatch(Session session, int code, int rpcId, ReadOnlySpan<byte> payload)
    {
        var handler = Find(code).Handle ?? throw new InvalidDataException($"Unknown service operation {code}.");
        return handler(session, code, rpcId, payload);
    }
}
