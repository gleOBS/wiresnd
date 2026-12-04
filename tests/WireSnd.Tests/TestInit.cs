using System.Runtime.CompilerServices;
using WireSnd.Core.Inputs;
using WireSnd.Core.Localization;

namespace WireSnd.Tests
{
    static class TestInit
    {
        /// <summary>
        /// The receiver tests use 127.0.0.1 and 127.0.0.2 as two different controllers; in the program both would be "this PC".
        /// The recognition itself is tested on separate <see cref="LocalHost"/> instances.
        /// </summary>
        [ModuleInitializer]
        internal static void Init()
        {
            LocalHost.Default.Off = true;
            // the tests check the Russian texts (the reference of the meaning); LocalizationTests never changes the language
            L.Use("ru");
        }
    }
}
