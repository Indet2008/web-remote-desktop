internal static class LogQueue
{
    private static readonly System.Collections.Concurrent.BlockingCollection<string> Lines = new(5000);

    static LogQueue()
    {
        Thread t = new(() =>
        {
            foreach (string line in Lines.GetConsumingEnumerable())
            {
                try { Console.WriteLine(line); } catch { }
            }
        }) { IsBackground = true, Name = "log" };
        t.Start();
    }

    public static void Write(string line) => Lines.TryAdd(line);
}
