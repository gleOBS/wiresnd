using WireSnd.Core.Localization;
namespace WireSnd.Core.Inputs
{
    /// <summary>Display names of the services. An unknown value is never shown as one of the known services.</summary>
    public static class InputServiceNames
    {
        public static string Of(InputService s)
        {
            switch (s)
            {
                case InputService.AirPlay: return "AirPlay";
                case InputService.Dlna: return "DLNA";
                case InputService.Bluetooth: return "Bluetooth";
                default: return L.T("in.service", (int)s);
            }
        }
    }
}
