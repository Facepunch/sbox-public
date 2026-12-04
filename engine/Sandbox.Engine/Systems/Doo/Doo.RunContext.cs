using System.Threading;

namespace Sandbox;

public partial class Doo
{
	internal class RunContext
	{
		public DooEngine Engine;
		public Doo Doo;
		public IHost Source;
		public Dictionary<string, object> LocalVariables = new( StringComparer.OrdinalIgnoreCase );
		public bool Stopped;
		internal Script Script;
		internal CancellationTokenSource Cancellation;

		internal void Stop()
		{
			Stopped = true;
			Cancellation?.Cancel();
		}

		internal void Clear()
		{
			Doo = default;
			Source = default;
			LocalVariables.Clear();
			Script = null;
			Cancellation?.Dispose();
			Cancellation = null;
			Stopped = false;
		}
	}
}
