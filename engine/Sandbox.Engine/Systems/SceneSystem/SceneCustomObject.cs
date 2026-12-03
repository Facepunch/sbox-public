using NativeEngine;

namespace Sandbox;

/// <summary>
/// A scene object that allows custom rendering within a scene world.
/// </summary>
public class SceneCustomObject : SceneObject
{
	public SceneCustomObject( SceneWorld sceneWorld )
	{
		Assert.IsValid( sceneWorld );

		MakeManaged( sceneWorld, null, ManagedFlags );

		// Start off with infinite bounds so it will actually get rendered
		// if the user forgets/doesn't need bounds.
		KeepFixedBounds( infinite: true );

		gameType = GetType().Assembly != typeof( SceneCustomObject ).Assembly;
		lock ( live ) live.Add( this );
	}

	// Every custom object made, for whether game code draws in a frame (GameDrawn); those gone are dropped as it looks
	static readonly List<SceneCustomObject> live = new();

	/// <summary>
	/// A custom object whose drawing runs game code - a game's own type, or one drawn by a <see cref="RenderOverride"/> - if
	/// any is alive, else null: a frame that has one draws on the main thread, since the render thread runs no game code.
	/// </summary>
	internal static SceneCustomObject GameDrawn()
	{
		lock ( live )
		{
			for ( int i = live.Count - 1; i >= 0; i-- )
			{
				var custom = live[i];
				if ( !custom.IsValid() )
				{
					live[i] = live[^1];
					live.RemoveAt( live.Count - 1 );
					continue;
				}

				if ( custom.IsGameDrawn ) return custom;
			}
		}

		return null;
	}

	/// <summary>Every live custom object whose drawing runs game code (<see cref="GameDrawn"/>), into <paramref name="into"/>.</summary>
	internal static void CopyGameDrawn( List<SceneCustomObject> into )
	{
		into.Clear();
		lock ( live )
		{
			foreach ( var custom in live )
			{
				if ( custom.IsValid() && custom.IsGameDrawn ) into.Add( custom );
			}
		}
	}

	/// <summary>Whether drawing this object runs game code: a game's own type, or a <see cref="RenderOverride"/>.</summary>
	internal bool IsGameDrawn => RenderOverride is not null || gameType;

	readonly bool gameType;

	// Out of the live list once gone: GameDrawn stops at the first game-drawn object, so it never reaches deleted ones behind
	// it, and a deleted object kept there holds its component (an editor gizmo's mesh component, its model) for good
	internal override void Destroyed()
	{
		base.Destroyed();
		lock ( live ) live.Remove( this );
	}

	/// <summary>Its drawing's recordings in the extract, by camera and layer kind (<see cref="Rendering.GameDrawExtract"/>).</summary>
	internal Rendering.GameDrawExtract.Slots DrawSlots;

	/// <summary>
	/// Whether its drawing is the same from every view (it reads nothing of the view it's drawn in), so a view the extract
	/// didn't record it for may replay another view's recording of the same kind instead of drawing nothing that frame
	/// (<see cref="Rendering.GameDrawExtract"/>). Off: a view-dependent drawing replayed for the wrong view draws wrongly.
	/// </summary>
	internal bool ViewIndependent { get; set; }

	/// <summary>The flags a custom object starts with (what native's <c>CManagedSceneObject::Create</c> set).</summary>
	internal const Rendering.SceneObjectFlags ManagedFlags = Rendering.SceneObjectFlags.IsTranslucent;

	/// <summary>
	/// What its drawing sets on the graphics attributes in a Borealis.Vulkan run of custom objects (<c>BorealisVulkanCustomDraw</c>):
	/// a set of its own, filled again each time it draws.
	/// </summary>
	internal RenderAttributes RunAttributes;

	/// <summary>
	/// Whether it has work before its draw that writes what the draw reads (<see cref="PrepareRunDraw"/>). Not a game's drawing,
	/// which replays what it recorded.
	/// </summary>
	internal virtual bool PreparesRunDraw => false;

	/// <summary>
	/// In a Borealis.Vulkan run of custom objects (<c>BorealisVulkanCustomDraw.DrawRun</c>), called for each object of the run before
	/// any of them draws: the work that writes what its draw reads (a line's vertices, text's glyph instances), whose copies and
	/// dispatches end the render pass they're recorded in. Done for the whole run first, the pass ends once for the run rather than
	/// once an object. Its next draw doesn't do it again. What it sets on the graphics attributes goes in <see cref="PrepareAttributes"/>.
	/// </summary>
	internal virtual void PrepareRunDraw()
	{
	}

	/// <summary>What <see cref="PrepareRunDraw"/> sets on the graphics attributes, kept apart from <see cref="RunAttributes"/>.</summary>
	internal RenderAttributes PrepareAttributes;

	internal void RenderInternal()
	{
		if ( !this.IsValid() )
			return;

		// A game's drawing replays what the extract recorded where it isn't run here (the render thread)
		if ( IsGameDrawn && Rendering.GameDrawExtract.Draws( this ) )
			return;

		RecordInternal();
	}

	/// <summary>Run the object's drawing: into the frame, or into a recording in the extract.</summary>
	internal void RecordInternal()
	{
		try
		{
			RenderSceneObject();
		}
		catch ( System.Exception e )
		{
			if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Error( e );
		}
	}

	/// <summary>
	/// Called by default version of <see cref="RenderSceneObject"/>.
	/// </summary>
	public Action<SceneObject> RenderOverride;

	/// <summary>
	/// Called when this scene object needs to be rendered.
	/// Invokes <see cref="RenderOverride"/> by default. See the <see cref="Graphics" /> library for a starting point.
	/// </summary>
	public virtual void RenderSceneObject()
	{
		RenderOverride?.Invoke( this );
	}

	internal override bool OwnsRenderObject => true;

	/// <summary>
	/// Whether this object's bounds are the extent of what it draws, so Borealis may cull it by its bounds and screen size
	/// like a model (<see cref="Borealis.CustomObject.BoundsExact"/>). Most custom objects draw anywhere, so it's off.
	/// </summary>
	internal virtual bool BoundsExact => false;

	internal override Borealis.RenderObject MakeRenderObject( Rendering.ISceneWorldRender render ) => new Rendering.BridgeCustomObject( this );

	internal override void WriteRender( Borealis.RenderObject obj, Rendering.SceneObjectChange change, Rendering.ISceneWorldRender render )
	{
		base.WriteRender( obj, change, render );
		if ( obj is Borealis.CustomObject custom ) WriteCustom( custom, change );
	}
}
