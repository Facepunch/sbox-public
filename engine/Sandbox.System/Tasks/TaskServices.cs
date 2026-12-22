using System.Threading.Tasks;
using Sandbox.Tasks;
using System.Threading;

namespace Sandbox.Tasks;

[SkipHotload]
internal static class TaskServices
{
	static readonly CancellationTokenSource DefaultCancellation = new();
	internal static bool EngineHostBound;
	internal static Func<object> Current = static () => null;
	internal static Action<object> SetCurrent = static _ => { };
	internal static Func<TaskSource> Source = static () => TaskSource.Create();
	internal static Func<CancellationTokenSource> CancellationSource = static () => DefaultCancellation;
	internal static Action Pump = static () => { };
	internal static Action Spin = static () => { };
}
