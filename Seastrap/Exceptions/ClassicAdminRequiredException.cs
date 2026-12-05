namespace Seastrap.Exceptions
{
    /// <summary>
    /// Thrown when launching a classic client needs the one-time elevated
    /// setup (hosts redirect / port reservation) before it can proceed.
    /// </summary>
    public class ClassicAdminRequiredException : Exception
    {
        public ClassicAdminRequiredException(string message) : base(message)
        {
        }
    }
}
