namespace Sandbox.Diagnostics;

// Retain the native fatal level even though the public event API groups it with errors.
internal enum LogSeverity { Trace, Debug, Info, Warn, Error, Fatal }
