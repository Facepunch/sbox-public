using System;
using Editor.MapEditor;
using Sandbox.ShaderCompiler.Slang;

namespace Editor;

/// <summary>
/// Compacts the managed heap while nobody uses the editor (<see cref="ClosedGameMemory.IdleCompacts"/>): a working session
/// leaves free space between what's live that only a blocking compaction gives back, a pause nobody sees once the editor has
/// had no input for a while and is unfocused or minimized. A background collection first measures what's free; the
/// compaction runs only when that's worth it (<see cref="ClosedGameMemory.Return"/>).
/// </summary>
internal static class IdleMemory
{
	/// <summary>When the editor last had input or focus (<see cref="Environment.TickCount64"/>).</summary>
	static long lastUse = Environment.TickCount64;

	/// <summary>When <see cref="Frame"/> last looked, so it looks once a second.</summary>
	static long lastLook;

	static Vector2 lastCursor;

	/// <summary>Whether this idle stretch has collected already; the next input starts a new stretch.</summary>
	static bool ranThisStretch;

	static Task running;

	/// <summary>Seconds since the editor last had input or focus.</summary>
	internal static double IdleSeconds => (Environment.TickCount64 - lastUse) / 1000.0;

	/// <summary>Whether the editor plays, loads or compiles anything: no compaction then.</summary>
	static bool Busy
	{
		get
		{
			if ( Game.IsPlaying || LoadingScreen.IsVisible ) return true;
			if ( Project.CompileGroup is { } group && (group.IsBuilding || group.NeedsBuild) ) return true;
			if ( EditorContentBuild.IsBuilding || GameSlangShaders.IsCompiling || SlangWorkers.Busy ) return true;
			return Hammer.Open && Hammer.IsBuildingMap;
		}
	}

	/// <summary>Each editor frame: note input, and once a second start a compaction if the editor's idle.</summary>
	internal static void Frame()
	{
		var now = Environment.TickCount64;
		if ( now - lastLook < 1000 ) return;
		lastLook = now;

		var window = EditorMainWindow.Current;
		if ( window is null || !window.IsValid ) return;

		// In use: focused, or the cursor moving over the unfocused window
		var cursor = Application.UnscaledCursorPosition;
		var hovered = cursor != lastCursor && !window.IsMinimized && window.IsUnderMouse;
		lastCursor = cursor;
		if ( (Native.QApp.IsApplicationActive() && !window.IsMinimized) || hovered )
		{
			lastUse = now;
			ranThisStretch = false;
			return;
		}

		if ( running is { IsCompleted: false } ) return;
		if ( !ClosedGameMemory.IdleCompacts( IdleSeconds, Busy, ClosedGameMemory.SecondsSinceCompaction, ranThisStretch ) ) return;

		ranThisStretch = true;
		running = CollectAsync();
	}

	/// <summary>
	/// A background collection, so what's free is current, then the compaction if nobody came back and nothing started
	/// meanwhile.
	/// </summary>
	static async Task CollectAsync()
	{
		BorealisVulkanRenderBackend.Breadcrumb( "background collection while the editor is idle, seconds:", (long)IdleSeconds );
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false );
		await Task.Delay( TimeSpan.FromSeconds( ClosedGameMemory.StepSeconds ) );
		if ( !ranThisStretch || Busy ) return;

		ClosedGameMemory.Return( $"{IdleSeconds / 60:F0} idle minutes" );
		NativeHeap.TrimLater();
	}
}
