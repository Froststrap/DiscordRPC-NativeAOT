using System;

namespace DiscordRPC.Helper
{
    internal class BackoffDelay
    {
        /// <summary>
        /// The maximum time the backoff can reach
        /// </summary>
        public int Maximum { get; private set; }

        /// <summary>
        /// The minimum time the backoff can start at
        /// </summary>
        public int Minimum { get; private set; }

        private int _fails;

        public BackoffDelay(int min, int max)
        {
            Minimum = min;
            Maximum = max;
        }

        /// <summary>
        /// Resets the backoff
        /// </summary>
        public void Reset()
        {
            _fails = 0;
        }

        public int NextDelay()
        {
            //Increment the failures
            _fails++;

            double diff = (Maximum - Minimum) / 100f;
            int current = (int)Math.Floor(diff * _fails) + Minimum;

            return Math.Min(Math.Max(current, Minimum), Maximum);
        }
    }
}
