using System.Security.Cryptography;
using System.Text;

namespace Remote;

internal static class SingleInstance
{
    private static Mutex _held;

    public static bool Acquire(string exe, TimeSpan wait)
    {
        if (_held != null)
            return true;
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((exe ?? "").ToLowerInvariant())))[..24];
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, @"Global\RemoteHost-" + id);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch
        {
            return true;
        }
        try
        {
            if (!mutex.WaitOne(wait))
            {
                mutex.Dispose();
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
        }
        _held = mutex;
        return true;
    }
}
