using System.Threading;

namespace Sandbox;

public partial class Scene
{
	private readonly object logSync = new();
	private readonly Queue<LogEvent> pendingLogs = new();
	private readonly List<LogEvent> _logBatch = new();
	private readonly List<Component.ILogListener> _logListeners = new();
	private static readonly AsyncLocal<bool> deliveringLogs = new();

	internal static void CaptureLogEvent( LogEvent entry )
	{
		if ( deliveringLogs.Value )
		{
			return;
		}

		// Capture the originating scene before background messages are forwarded to the main thread.
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() || scene.IsEditor )
		{
			return;
		}

		entry = entry.WithWeakArguments();
		entry.Exception = null;
		lock ( scene.logSync )
		{
			if ( !scene.IsValid )
			{
				return;
			}

			scene.pendingLogs.Enqueue( entry );
			while ( scene.pendingLogs.Count > 512 )
			{
				scene.pendingLogs.Dequeue();
			}
		}
	}

	internal void DispatchLogEvents()
	{
		var useShared = !deliveringLogs.Value;
		List<LogEvent> batch;
		lock ( logSync )
		{
			if ( pendingLogs.Count == 0 )
			{
				return;
			}

			if ( GetIndexSet( typeof( Component.ILogListener ) ) is null )
			{
				pendingLogs.Clear();
				return;
			}

			batch = useShared ? _logBatch : new List<LogEvent>( pendingLogs.Count );
			while ( pendingLogs.TryDequeue( out var e ) )
			{
				batch.Add( e );
			}
		}

		var listeners = useShared ? _logListeners : new List<Component.ILogListener>();
		var prevDelivering = deliveringLogs.Value;
		deliveringLogs.Value = true;
		try
		{
			GetAll( listeners );

			foreach ( var entry in batch )
			{
				foreach ( var listener in listeners )
				{
					if ( listener is not Component component || !component.IsValid || !component.Active )
					{
						continue;
					}

					try
					{
						listener.OnLog( entry );
					}
					catch ( Exception exception )
					{
						Log.Warning( exception, "Exception in log listener" );
					}
				}
			}
		}
		finally
		{
			if ( useShared )
			{
				_logBatch.Clear();
				_logListeners.Clear();
			}

			deliveringLogs.Value = prevDelivering;
		}
	}
}
