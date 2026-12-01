"""Generate and JIT real LuminNet routes. Isolate dispatch with a fixed 64-byte unmanaged codec."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[2]

PROGRAM = """
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LuminNet;
using LuminNet.Generated;

LuminNetRuntime.Initialize(LuminNet.Log.NullLog.Instance);
var route = (LuminNetDispatchHandler)LuminNetDispatch.Dispatch;
var bytes = new byte[64];
var session = new Session();
var count = Enum.GetValues<LuminNetOpCode>().Length;
var keys = new int[count];
for (int i = 0; i < count; i++) {
    keys[i] = (int)Enum.Parse<LuminNetOpCode>("Route" + i);
    route(session, keys[i], 0, bytes).GetAwaiter().GetResult();
    if (Handlers.Seen != i) throw new Exception("Wrong route " + i);
}
foreach (var invalid in new[] { (-1, 0), (keys[0], 1) }) {
    try { route(session, invalid.Item1, invalid.Item2, bytes).GetAwaiter().GetResult(); }
    catch (InvalidDataException) { continue; }
    throw new Exception("Invalid route accepted");
}
uint random = 42;
int total = 1_000_000;
long before = GC.GetAllocatedBytesForCurrentThread(), t = Stopwatch.GetTimestamp();
for (int i = 0; i < total; i++) {
    random = unchecked(random * 1664525u + 1013904223u);
    route(session, keys[(int)(((ulong)random * (uint)count) >> 32)], 0, bytes).GetAwaiter().GetResult();
}
long ticks = Stopwatch.GetTimestamp() - t, allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Console.WriteLine(FormattableString.Invariant($"routes={count} ns/op={ticks * (1e9 / Stopwatch.Frequency) / total:F1} allocated={allocated}"));
if (allocated != 0) throw new InvalidOperationException("Dispatch allocated after warmup");
"""
CODEC = """
namespace LuminPack {
    internal static class LuminPackSerializer {
        public static void Serialize<T>(T value, Utility.LuminBufferWriter output) where T:unmanaged {
            var span = ((System.Buffers.IBufferWriter<byte>)output).GetSpan(64);
            System.Runtime.InteropServices.MemoryMarshal.Write(span, in value);
            output.Advance(64);
        }
        public static int Deserialize<T>(System.ReadOnlySpan<byte> input, ref T value) where T:unmanaged {
            value = System.Runtime.InteropServices.MemoryMarshal.Read<T>(input);
            return 64;
        }
    }
}
"""


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--counts", type=int, nargs="+", default=[8, 128, 1024])
    parser.add_argument("--generator", type=Path, help="optional archived generator DLL")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    results = []
    if args.generator:
        generator = '<Analyzer Include="' + escape(str(args.generator.resolve())) + '" />'
    else:
        generator = '<ProjectReference Include="' + escape(str(ROOT/"src/LuminNet.Generator/LuminNet.Generator.csproj")) + '" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />'
    for n in args.counts:
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            runtime = escape(str(ROOT/"src/LuminNet.Core/LuminNet.Core.csproj"))
            (path/"Scale.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
<OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
<Nullable>enable</Nullable></PropertyGroup><ItemGroup><ProjectReference Include="{runtime}"/>{generator}
</ItemGroup><Target Name="IsolateDispatchCodec" BeforeTargets="CoreCompile"><ItemGroup><Analyzer Remove="@(Analyzer)" Condition="\'%(Analyzer.NuGetPackageId)\' == \'LuminPack\'"/></ItemGroup></Target></Project>""")
            models = [f"[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size=64)] public struct Route{i} {{ public int Id; }}" for i in range(n)]
            handlers = [f"[LuminNet.Attribute.LuminProtocol(typeof(Route{i}))] public static void Handle(LuminNet.Session s, Route{i} m) => Seen = {i} + m.Id;" for i in range(n)]
            (path/"Program.cs").write_text(PROGRAM)
            (path/"Handlers.cs").write_text("\n".join(models) + "\npublic static class Handlers { public static int Seen;\n" + "\n".join(handlers) + "\n}\n" + CODEC)
            subprocess.run(["dotnet","build","-c","Release","-v:q"], cwd=path, check=True)
            output = path/"jit.txt"
            env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_JitDisasm="LuminNet.Generated.LuminNetDispatch:Dispatch", DOTNET_JitStdOutFile=str(output))
            run = subprocess.run(["dotnet",path/"bin/Release/net10.0/Scale.dll"], cwd=path, env=env, check=True, capture_output=True, text=True)
            asm = output.read_text()
            size = next(line for line in asm.splitlines() if "Total bytes of code" in line)
            lines = asm.split("_IG01:", 1)[1].split("_IG02:", 1)[0].splitlines()[1:-1]
            prologue = "\n".join(line.strip() for line in lines if line.strip())
            print(run.stdout.strip(), size, prologue, sep="\n")
            results.append(dict(routes=n, timing=run.stdout.strip(), native_bytes=int(size.split()[-1]), prologue=prologue))
            if args.output:
                args.output.write_text(json.dumps(results, indent=2) + "\n")


if __name__ == "__main__":
    main()