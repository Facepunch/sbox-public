using Sandbox.Rendering;
using Sandbox.Utility;
using System.Buffers;
using System.Threading;

namespace Sandbox;

public sealed partial class CameraComponent : Component, Component.ExecuteInEditor
{
	readonly record struct CommandListEntry( int Priority, CommandList List );

	// A registration as a frame draws it: the list and its flags when the frame was prepared
	readonly record struct TakenCommandList( CommandList List, CommandList.Flag Flags );

	// The registrations a prepared view runs, kept on its scene camera (SceneCamera.TakenCommandLists): this component's
	// copy for that view. Its lists are reused from one preparation to the next.
	sealed class TakenCommandLists( CameraComponent owner )
	{
		public readonly CameraComponent Owner = owner;
		public readonly Dictionary<Stage, List<TakenCommandList>> Stages = new();
	}

	// Stage hooks run on render worker threads, and one camera can be rendering several views at
	// once (a planar reflection or refraction capture drawn with the viewing camera). The registrations
	// the game edits are copied, with each list's flags, when a view of the camera is prepared for a
	// frame (TakeCommandLists), with nothing drawing it, onto that view's scene camera; the view's
	// planning and stages read only that copy, so an update that adds or removes a list, or changes its
	// flags, while the render thread draws the previous frame changes the next frame, not that one, and
	// preparing another view (the editor's, borrowing these hooks) doesn't change what this one runs.
	readonly Lock _commandListLock = new();
	readonly Dictionary<Stage, List<CommandListEntry>> commandlists = new();

	// This component's copy for each scene camera it prepared, reused when another component's copy (the editor's camera
	// takes its own, then the main camera's) was put on the camera since
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneCamera, TakenCommandLists> takenByCamera = new();

	/// <summary>
	/// Add a command list to the render
	/// </summary>
	public void AddCommandList( CommandList buffer, Stage stage, int order = 0 )
	{
		// A null registration would throw where the camera is prepared, which drops the whole frame
		ArgumentNullException.ThrowIfNull( buffer );

		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) )
			{
				list = new List<CommandListEntry>();
				commandlists[stage] = list;
			}

			// Keep render workers read-only, and preserve registration order for equal priorities.
			var index = list.Count;
			while ( index > 0 && list[index - 1].Priority > order )
				index--;

			list.Insert( index, new CommandListEntry( order, buffer ) );
		}
	}

	/// <summary>
	/// Remove an entry
	/// </summary>
	public void RemoveCommandList( CommandList buffer, Stage stage )
	{
		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) )
				return;

			RemoveCommandListEntries( list, buffer );
		}
	}

	/// <summary>
	/// Remove an entry
	/// </summary>
	public void RemoveCommandList( CommandList buffer )
	{
		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
			{
				RemoveCommandListEntries( list, buffer );
			}
		}
	}

	/// <summary>
	/// Remove matching registrations without allocating a capturing predicate. Caller holds the lock.
	/// </summary>
	private static void RemoveCommandListEntries( List<CommandListEntry> list, CommandList buffer )
	{
		for ( var i = list.Count - 1; i >= 0; i-- )
		{
			if ( list[i].List == buffer )
				list.RemoveAt( i );
		}
	}

	/// <summary>
	/// Remove all entries in this stage
	/// </summary>
	public void ClearCommandLists( Stage stage )
	{
		lock ( _commandListLock )
		{
			// Retain capacity for callers that clear and rebuild registrations every frame.
			if ( commandlists.TryGetValue( stage, out var list ) )
				list.Clear();
		}
	}

	/// <summary>
	/// Remove all command list registrations.
	/// </summary>
	public void ClearCommandLists()
	{
		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
				list.Clear();
		}
	}

	// This component's copy for the view drawn with camera, or null when it hasn't prepared that view
	TakenCommandLists TakenFor( SceneCamera camera ) => camera?.TakenCommandLists is TakenCommandLists taken && taken.Owner == this ? taken : null;

	/// <summary>
	/// Whether the view drawn with <paramref name="camera"/> runs a command list at <paramref name="stage"/>: its copy's
	/// registrations, or the registrations as they are for a view this component never prepared.
	/// </summary>
	internal bool HasCommandLists( SceneCamera camera, Stage stage )
	{
		if ( TakenFor( camera ) is { } taken )
			return taken.Stages.TryGetValue( stage, out var lists ) && lists.Count > 0;

		lock ( _commandListLock )
			return commandlists.TryGetValue( stage, out var list ) && list.Count > 0;
	}

	/// <summary>
	/// Copy the registrations, in order and with each list's flags, onto <paramref name="camera"/> for the frame being
	/// prepared with it: what its planning and stages read (<see cref="ExecuteCommandLists"/>, <see cref="HasCommandLists"/>).
	/// On the main thread outside a drawing block, only while the render thread isn't drawing a frame (which reads the last
	/// copy); otherwise the last copy stays.
	/// </summary>
	internal void TakeCommandLists( SceneCamera camera )
	{
		if ( camera is null || !ThreadSafe.IsMainThread || ThreadSafe.IsRenderThread || Graphics.IsActive || RenderSync.RenderThreadDrawing ) return;

		var taken = TakenFor( camera );
		if ( taken is null )
		{
			if ( !takenByCamera.TryGetValue( camera, out taken ) )
			{
				taken = new TakenCommandLists( this );
				takenByCamera.Add( camera, taken );
			}

			camera.TakenCommandLists = taken;
		}

		lock ( _commandListLock )
		{
			foreach ( var (stage, list) in commandlists )
			{
				if ( !taken.Stages.TryGetValue( stage, out var lists ) )
				{
					lists = new List<TakenCommandList>( list.Count );
					taken.Stages[stage] = lists;
				}

				lists.Clear();
				foreach ( var entry in list )
					lists.Add( new TakenCommandList( entry.List, entry.List.Flags ) );
			}
		}
	}

	/// <summary>
	/// When nothing would draw at <paramref name="stage"/> (no command list there, and nothing that reacts to render stages
	/// draws there), say so and leave done what running it would have: then the stage isn't run. On the render thread.
	/// </summary>
	bool TrySkipStage( SceneCamera camera, Stage stage )
	{
		if ( MayDrawAt( camera, stage ) ) return false;
		Scene.RenderThreadEventSkipped( this, stage );
		return true;
	}

	/// <summary>Whether a command list or something that reacts to render stages may draw at <paramref name="stage"/>.</summary>
	bool MayDrawAt( SceneCamera camera, Stage stage ) => MayDrawAt( camera, stage, null );

	static readonly ProfileScope _executeCommandList = new( "Camera.ExecuteCommandList" );

	/// <summary>
	/// What the custom command lists the view drawn with <paramref name="camera"/> runs read (<see cref="CommandList.Inputs"/>):
	/// its copy's registrations, or the registrations as they are for a view this component never prepared. A list whose
	/// blits nobody declared may read normals; the built-in HUD and overlay commands read none of the frame.
	/// </summary>
	StageInputs CustomCommandListInputs( SceneCamera camera )
	{
		var inputs = StageInputs.None;
		if ( TakenFor( camera ) is { } taken )
		{
			foreach ( var list in taken.Stages.Values )
			{
				foreach ( var entry in list )
				{
					if ( entry.List != _hudCommandList && entry.List != _overlayCommandList )
						inputs |= entry.List.Inputs;
				}
			}

			return inputs;
		}

		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
			{
				foreach ( var entry in list )
				{
					if ( entry.List != _hudCommandList && entry.List != _overlayCommandList )
						inputs |= entry.List.Inputs;
				}
			}
		}

		return inputs;
	}

	/// <summary>
	/// What the drawing at <paramref name="stage"/> in the view drawn with <paramref name="camera"/> reads, for the view's
	/// <see cref="StagePlan"/> (<paramref name="plan"/>, which says what its output copy took): its command lists' (the view's
	/// copy, as <see cref="HasCommandLists"/> reads) and what reacts to render stages there. On the render thread.
	/// </summary>
	StageInputs InputsAt( SceneCamera camera, Stage stage, StagePlan plan )
	{
		var inputs = Scene.RenderThreadEventInputsAt( this, stage, plan );
		if ( TakenFor( camera ) is { } taken )
		{
			// The view's copy: written only while nothing draws, so read without the lock
			if ( taken.Stages.TryGetValue( stage, out var lists ) )
			{
				foreach ( var entry in lists )
					if ( Runs( entry.Flags, camera ) ) inputs |= entry.List.Inputs;
			}

			return inputs;
		}

		lock ( _commandListLock )
		{
			if ( commandlists.TryGetValue( stage, out var list ) )
			{
				foreach ( var entry in list )
					if ( Runs( entry.List.Flags, camera ) ) inputs |= entry.List.Inputs;
			}
		}

		return inputs;
	}

	/// <summary>
	/// Whether a list registered with <paramref name="flags"/> runs in the view drawn with <paramref name="camera"/>: a post
	/// processing list doesn't where the camera or the view turns post processing off (the view's switch is only known inside
	/// its block). What its replay (<see cref="ExecuteCommandList"/>) and the view's planning both ask.
	/// </summary>
	static bool Runs( CommandList.Flag flags, SceneCamera camera )
		=> !flags.Contains( CommandList.Flag.PostProcess ) || camera is null
			|| (camera.EnablePostProcessing && !(Graphics.IsActive && !Graphics.PostProcessEnabled));

	/// <summary>Whether a command list that runs in the view drawn with <paramref name="camera"/> is registered at <paramref name="stage"/>.</summary>
	bool HasRunningCommandLists( SceneCamera camera, Stage stage )
	{
		if ( TakenFor( camera ) is { } taken )
		{
			if ( !taken.Stages.TryGetValue( stage, out var lists ) ) return false;
			foreach ( var entry in lists )
				if ( Runs( entry.Flags, camera ) ) return true;
			return false;
		}

		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) ) return false;
			foreach ( var entry in list )
				if ( Runs( entry.List.Flags, camera ) ) return true;
			return false;
		}
	}

	/// <summary>Whether a command list or something that reacts to render stages may draw at <paramref name="stage"/> in the view drawn with <paramref name="camera"/>, of <paramref name="plan"/>.</summary>
	bool MayDrawAt( SceneCamera camera, Stage stage, StagePlan plan ) => HasRunningCommandLists( camera, stage ) || Scene.RenderThreadEventDrawsAt( this, stage, plan );

	/// <summary>
	/// Called during the render pipeline on a worker thread. A view's command lists and stage events run again every frame it's
	/// drawn, so they don't wait for pipelines (<see cref="SkipsUnmadePipelines"/>).
	/// </summary>
	private void ExecuteCommandLists( Stage stage, SceneCamera currentCamera )
	{
		if ( !SkipsUnmadePipelines( currentCamera ) )
		{
			RunCommandLists( stage, currentCamera );
			return;
		}

		using ( Borealis.RedrawnEveryFrame.Begin() )
			RunCommandLists( stage, currentCamera );
	}

	/// <summary>
	/// Whether what a view draws every frame it's drawn (its command lists, stage events, early post processing and screen
	/// panels; the window's UI overlay too) doesn't wait for a pipeline it asks for that isn't made yet: on Borealis it's made on
	/// the device's workers (<see cref="Borealis.RedrawnEveryFrame"/>) while a surface's draws use its generic pipeline and a
	/// .shader's draws and dispatches are skipped, rather than the frame waiting for it (a second or more with an empty driver
	/// cache). Not for a view drawn once (<see cref="SceneCamera.RendersOnce"/>), nor with <see cref="DrawsWaitForPipelines"/>.
	/// </summary>
	internal static bool SkipsUnmadePipelines( SceneCamera camera ) => !DrawsWaitForPipelines && camera is not { RendersOnce: true };

	/// <summary>
	/// Whether views' per-frame drawing waits for the pipelines it asks for, so what it draws is all there the first time
	/// (<c>-wait-for-shaders</c>: tests and captures), rather than skipping draws while workers make them.
	/// </summary>
	internal static bool DrawsWaitForPipelines { get; set; }

	void RunCommandLists( Stage stage, SceneCamera currentCamera )
	{
		Scene.RunRenderThreadEvent( this, stage, currentCamera.StagePlan );

		if ( TakenFor( currentCamera ) is { } taken )
		{
			// The view's copy: written only while nothing draws, so read without the lock
			if ( !taken.Stages.TryGetValue( stage, out var lists ) ) return;
			foreach ( var entry in lists )
				ExecuteCommandList( entry.List, entry.Flags, currentCamera );
			return;
		}

		// Never prepared for a frame (rendered by hand): the registrations as they are, copied so callbacks can change them
		CommandListEntry[] entries;
		int count;
		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) || list.Count == 0 )
				return;

			count = list.Count;
			entries = ArrayPool<CommandListEntry>.Shared.Rent( count );
			list.CopyTo( entries );
		}

		try
		{
			// The rented array can be larger than the captured registration count.
			for ( var i = 0; i < count; i++ )
				ExecuteCommandList( entries[i].List, entries[i].List.Flags, currentCamera );
		}
		finally
		{
			ArrayPool<CommandListEntry>.Shared.Return( entries, clearArray: true );
		}
	}

	static void ExecuteCommandList( CommandList list, CommandList.Flag flags, SceneCamera currentCamera )
	{
		using ( _executeCommandList.Start( list.DebugName ) )
		{
			// The view decides too: a reflection or other secondary view can turn post processing off.
			if ( !Runs( flags, currentCamera ) ) return;

			list.ExecuteOnRenderThread( planned: true );
		}
	}
}
