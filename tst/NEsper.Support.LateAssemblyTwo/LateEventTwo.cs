namespace com.espertech.esper.lateassembly
{
    /// <summary>
    /// An event class in an assembly of its own, which a test or check loads by path after the process has started.
    /// Nothing may reference it at compile time.
    /// </summary>
    public class LateEventTwo
    {
        public int LateValue { get; set; }
    }
}
