namespace LineBoard.Core.Services;

public interface IChimeService
{
    void PlayArrival();
}

public sealed class NullChimeService : IChimeService
{
    public void PlayArrival() { }
}
