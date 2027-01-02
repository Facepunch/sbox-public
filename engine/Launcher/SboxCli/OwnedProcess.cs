using System.Diagnostics;

namespace Sandbox.Cli;

/// <summary>
/// Starts instances whose lifetime belongs to this CLI.
/// </summary>
internal static class OwnedProcess
{
	/// <summary>
	/// Start an instance that the OS kills when this CLI exits, however it exits.
	/// </summary>
	internal static Process Start( string executable, string directory, IReadOnlyList<string> arguments )
	{
		if ( !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() )
			throw new PlatformNotSupportedException( "Launching owned instances requires Windows or Linux. Use --connect for an existing instance." );

		// The child inherits no handles and gets the null device for stdio: engine output must never corrupt
		// the MCP stream or keep the client's pipe open after this bridge exits. Logs stay on disk.
		using var nul = File.OpenNullHandle();
		var info = new ProcessStartInfo( executable )
		{
			WorkingDirectory = directory,
			KillOnParentExit = true,
			CreateNoWindow = true,
			UseShellExecute = false,
			InheritedHandles = [],
			StandardInputHandle = nul,
			StandardOutputHandle = nul,
			StandardErrorHandle = nul,
		};

		foreach ( var argument in arguments )
			info.ArgumentList.Add( argument );

		return Process.Start( info );
	}
}
