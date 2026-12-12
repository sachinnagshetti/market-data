using System;

namespace KiteConnectSample.Strategies
{
    public class HelloStrategy : IStrategy
    {
        public string Name => "Hello Strategy";

        public void Execute()
        {
            Console.WriteLine("Hello from strategy!");
        }
    }
}
