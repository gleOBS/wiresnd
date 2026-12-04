using System;
using System.Security.Cryptography;

namespace WireSnd.Core.Net
{
    /// <summary>Random identifiers (stream, session, request ids) from the system's generator; never 0.</summary>
    internal static class SecureRandom
    {
        public static uint NextId()
        {
            var b = new byte[4];
            using (var g = RandomNumberGenerator.Create())
                while (true)
                {
                    g.GetBytes(b);
                    uint v = BitConverter.ToUInt32(b, 0) & 0x7FFFFFFF;   // the old ids were 31-bit
                    if (v != 0) return v;
                }
        }
    }
}
