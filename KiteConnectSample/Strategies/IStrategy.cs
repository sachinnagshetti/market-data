namespace KiteConnectSample.Strategies
{
    public interface IStrategy
    {
        string Name { get; }
        void Execute();
    }
}
