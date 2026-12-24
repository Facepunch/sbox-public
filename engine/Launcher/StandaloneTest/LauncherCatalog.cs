using Sandbox.Services;
using System.Diagnostics;

namespace Sandbox;

internal static class LauncherCatalog
{
	static readonly TaskCompletionSource ready = new( TaskCreationOptions.RunContinuationsAsynchronously );
	internal static Task Ready => ready.Task;
	internal static PublicCatalogClient Client { get; private set; }
	internal static void Start()
	{
		try { Client = new PublicCatalogClient(); ready.TrySetResult(); }
		catch ( Exception e ) { ready.TrySetException( e ); }
	}
	static readonly Dictionary<string, Task<PublicPackageSummary>> packages = new( StringComparer.OrdinalIgnoreCase );
	internal static Task<PublicPackageSummary> GetPackageAsync( string ident )
	{
		if ( packages.TryGetValue( ident, out var pending ) && !pending.IsFaulted && !pending.IsCanceled ) return pending;
		return packages[ident] = Client.GetPackageAsync( ident );
	}
	internal static void Shutdown() => Client?.Dispose();
	internal static void Open( string target )
	{
		if ( string.IsNullOrWhiteSpace( target ) ) return;
		try { using var process = Process.Start( new ProcessStartInfo( target ) { UseShellExecute = true } ); }
		catch ( Exception e ) { Log.Warning( e, $"Couldn't open {target}" ); }
	}
}
