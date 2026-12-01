using LuminNet;

namespace Samples;

public readonly record struct Add(int A, int B) : IRpc<int>;
