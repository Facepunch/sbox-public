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
				await Module.WarmupAllMethodsAsync( token, LoadingScreen.IsVisible ? YieldLoadingFrame : null );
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

	/// <summary>
	/// Resumes binding at the next engine frame start, including while the game scene is still loading.
	/// </summary>
	private static Task YieldLoadingFrame( CancellationToken token ) => FrameStartWaiters.Next().WaitAsync( token );

	/// <summary>
	/// Starts the shared interpreter for publications made during play.
	/// </summary>
	private void WarmMethods()
	{
		var warming = Module.WarmupAsync();
		if ( warming.IsCompletedSuccessfully || warming.IsCanceled )
		{
			return;
		}

		// This observer retains no game context, instance or generation. Normal execution still reports
		// the original compilation failure if the affected method is called.
		using ( ExecutionContext.SuppressFlow() )
		{
			_ = warming.ContinueWith( static task => Log.Warning( $"Script method warmup failed: {task.Exception}" ),
				CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default );
		}
	}
}
