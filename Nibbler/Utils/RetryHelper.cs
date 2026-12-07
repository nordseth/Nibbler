using System;
using System.IO;
using System.Threading.Tasks;

namespace Nibbler.Utils
{
    public static class RetryHelper
    {
        public static async Task Retry(int times, ILogger logger, Func<Task> action)
        {
            int tries = 0;
            while (true)
            {
                try
                {
                    await action();
                    return;
                }
                catch (Exception ex) when (ex.GetBaseException() is not InvalidDataException)
                {
                    if (tries >= times)
                    {
                        throw;
                    }
                    else
                    {
                        logger.LogWarning($"failed, but will retry ({ex.GetType().Name})");

                        tries++;
                    }
                }
            }
        }
    }
}
