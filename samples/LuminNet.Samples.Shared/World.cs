using LuminNet;

namespace Samples;

public readonly record struct Position(float X, float Y);

public interface IWorld : IRpcService
{
    Position GetPosition(int playerId);
    void Move(int playerId, Position position);
}
