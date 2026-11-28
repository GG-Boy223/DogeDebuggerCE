namespace DogeDebugger.Core.Symbols;

internal static class DbgHelpSynchronization
{
    // DbgHelp is process-global and single-threaded, including symbol queries
    // against different target processes and separate symbol-session handles.
    internal static readonly object Gate = new();
}
