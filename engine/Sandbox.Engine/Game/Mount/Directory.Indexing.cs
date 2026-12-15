using System.Threading;

namespace Sandbox.Mounting;

public static partial class Directory
{
	static readonly ProfileScope indexMountScope = new( "Mounting.Directory.IndexMount" );

	/// <summary>
	/// Index every enabled mount that isn't indexed yet, several at once on worker threads.
	/// Waits for the shipped mounts still loading at startup first, so none of them is left out.
	/// Calls <paramref name="progress"/> on the calling thread with (done, total) as each one finishes.
	/// </summary>
	internal static async Task IndexMounts( Action<int, int> progress, CancellationToken token = default )
	{
		await WaitForSourcesAsync();
		token.ThrowIfCancellationRequested();

		var mounts = _system?.All.Where( x => x.IsMounted && !x.IsIndexed ).ToArray() ?? [];
		if ( mounts.Length == 0 ) return;

		using var slots = new SemaphoreSlim( Math.Max( 2, Environment.ProcessorCount / 2 ) );
		var pending = mounts.Select( x => Task.Run( () => IndexMount( x, slots, token ), token ) ).ToList();

		progress( 0, mounts.Length );

		// Wait for every task, even when cancelled, so none of them touch slots after it's disposed
		while ( pending.Count > 0 )
		{
			var finished = await Task.WhenAny( pending );
			pending.Remove( finished );

			if ( !token.IsCancellationRequested )
				progress( mounts.Length - pending.Count, mounts.Length );
		}

		token.ThrowIfCancellationRequested();
	}

	static async Task IndexMount( BaseGameMount mount, SemaphoreSlim slots, CancellationToken token )
	{
		await slots.WaitAsync( token );

		try
		{
			using var scope = indexMountScope.Start( mount.Ident );
			mount.Index();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't index mount '{mount.Ident}'" );
		}
		finally
		{
			slots.Release();
		}
	}
}
