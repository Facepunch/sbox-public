namespace Sandbox.Rendering;

public sealed unsafe partial class CommandList
{
	/// <summary>
	/// Marks a section of this command list for graphics debuggers (a RenderDoc label on Borealis.Vulkan, whose passes its own
	/// pass timer times). Bound with a <c>using</c> block, which is what decides where the section ends.
	/// </summary>
	public ProfilingScope ProfileScope( ProfilingSampler sampler )
	{
		if ( sampler is null )
			return default;

		AddEntry( &ExecuteBeginScope, new Entry { Object1 = sampler }, StageInputs.None );

		return new ProfilingScope( this );
	}

	/// <summary>
	/// A marked section in a command list. Closes at the end of its <c>using</c> block.
	/// </summary>
	public ref struct ProfilingScope
	{
		private CommandList _list;

		internal ProfilingScope( CommandList list )
		{
			_list = list;
		}

		public void Dispose()
		{
			if ( _list is null )
				return;

			_list.AddEntry( &ExecuteEndScope, default, StageInputs.None );
			_list = null;
		}
	}

	/// <summary>
	/// A scope open during this execution: the Borealis.Vulkan list a debug label was begun on, for graphics debuggers, and its
	/// GPU timer scope while GPU passes are shown (-1 when there's none).
	/// </summary>
	internal struct OpenScope
	{
		public Borealis.Vulkan.CommandList Label;
		public int Timer;
	}

	/// <summary>
	/// Time every scope with Borealis.Vulkan's pass timer whatever the dev tools show (<c>-time-profile-scopes</c>): what a probe
	/// reading the passes needs to split an effect's work.
	/// </summary>
	internal static bool TimeScopes = Sandbox.Utility.CommandLine.HasSwitch( "-time-profile-scopes" );

	/// <summary>
	/// Begin a scope on the render thread. Checked here rather than at record time so toggling the profiler takes effect immediately
	/// </summary>
	internal static OpenScope OpenScopeFor( ProfilingSampler sampler )
	{
		// On Borealis.Vulkan a debug label around the scope (its passes are timed by Borealis's own pass timer)
		if ( Graphics.Backend is BorealisVulkanRenderBackend { Context.List: { } list } backend )
		{
			list.BeginLabel( sampler.Name );

			// Timed as a scope of its own while something shows GPU passes, so effects inside the engine's blocks have rows
			var timer = Diagnostics.GpuProfilerStats.Enabled || TimeScopes ? backend.ScopeTimer : null;
			return new OpenScope { Label = list, Timer = timer?.Begin( list, sampler.Name, Borealis.Backend.PassTimer.ScopeKind.Own, count: false ) ?? -1 };
		}

		return default;
	}

	static void ExecuteBeginScope( ref Entry entry, CommandList commandList )
	{
		var sampler = (ProfilingSampler)entry.Object1;

		commandList.state.openScopes.Push( OpenScopeFor( sampler ) );
	}

	static void ExecuteEndScope( ref Entry entry, CommandList commandList )
	{
		if ( !commandList.state.openScopes.TryPop( out var open ) )
			return;

		CloseScope( open );
	}

	static void CloseScope( OpenScope open )
	{
		// Ended on the list it began on, while that's still the one recording (a block that ended took its labels with it)
		if ( open.Label is not null && Graphics.Backend is BorealisVulkanRenderBackend { Context.List: { } list } backend && list == open.Label )
		{
			if ( open.Timer >= 0 ) backend.ScopeTimer?.End( list, open.Timer );
			list.EndLabel();
		}
	}

	/// <summary>
	/// Close anything left open by a missing Dispose, so a recording mistake can't leak a timestamp query for the rest of the frame
	/// </summary>
	void CloseLeakedScopes()
	{
		while ( state.openScopes.TryPop( out var open ) )
		{
			CloseScope( open );
		}
	}
}
