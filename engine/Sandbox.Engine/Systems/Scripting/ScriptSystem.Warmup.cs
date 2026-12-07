using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	[ConVar( "script_warmup_startup", ConVarFlags.Protected, Help = "Prepare all published script functions before entering the game." )]
	internal static bool WarmupAtStartup { get; set; } = true;

	/// <summary>
	/// Prepares the published game and addon functions before entering the scene.
	/// </summary>
	internal async Task PrepareStartupMethodsAsync( CancellationToken token )
	{
		CheckContextAccess();
		if ( !WarmupAtStartup || Module.Revision == 0 )
		{
			return;
		}

		LoadingScreen.Title = "Preparing Script Methods";
		var elapsed = System.Diagnostics.Stopwatch.StartNew();
		var frame = Application.FrameCount;
		int errors = 0;
		while ( true )
		{
			token.ThrowIfCancellationRequested();
			CheckContextAccess();
			try
			{
				// Capture the published generation on its owning thread before scheduling the work.
				await Task.Run( Module.CreateMethodWarmup( token ) );
				break;
			}
			catch ( OperationCanceledException ) when ( !token.IsCancellationRequested && !IsDisposed )
			{
				// A live edit can replace the generation while the loading screen draws.
				continue;
			}
			catch ( Breen.ScriptException error ) when ( error.Code == "SCR_BIND" && !IsDisposed )
			{
				continue;
			}
			catch ( AggregateException failures )
			{
				// Keep unrelated addons playable. Invalid bodies retain their original diagnostics.
				foreach ( var error in failures.Flatten().InnerExceptions )
				{
					var location = Breen.ScriptStackTrace.GetFrames( error ).FirstOrDefault();
					Log.Warning( $"Script warmup: {location?.FilePath}:{location?.Line} {error.Message}" );
					errors++;
				}
				break;
			}
		}
		Log.Info( $"Prepared script methods in {elapsed.Elapsed.TotalSeconds:F2}s across {Application.FrameCount - frame} loading frames ({errors} errors)" );
	}
}
