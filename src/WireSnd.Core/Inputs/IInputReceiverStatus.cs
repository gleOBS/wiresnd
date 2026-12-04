namespace WireSnd.Core.Inputs
{
    /// <summary>
    /// Optional for an <see cref="IInputReceiver"/>: a short detail the runtime appends to "работает"
    /// ("работает · подключено 1"). May be called from any thread; empty means nothing to add.
    /// </summary>
    public interface IInputReceiverStatus
    {
        string Status { get; }
    }
}
