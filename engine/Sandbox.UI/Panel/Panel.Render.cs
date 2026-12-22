using Sandbox.Engine;
using Sandbox.Rendering;
using System.Runtime.CompilerServices;

namespace Sandbox.UI;

public partial class Panel
{
	sealed class DrawCallbacks( Type owner )
	{
		/// <summary>The most derived type overriding OnDraw, or null when none does.</summary>
		internal readonly Type Owner = owner;
	}

	static readonly ConditionalWeakTable<Type, DrawCallbacks> _drawCallbacks = new();
	Type _drawCallbackOwner;
	bool _hasDrawCallback;

	void UpdateDrawCallbacks()
	{
		if ( !_drawCallbacks.TryGetValue( GetType(), out var callbacks ) )
		{
			// Taking the virtual delegates preserves their metadata under trimming. Enumerating the
			// type's methods can miss overrides in NativeAOT and silently skip all label/image drawing.
			var owner = ((Action<Painter>)OnDraw).Method.DeclaringType;
#pragma warning disable CS0618
			var legacyOwner = ((Action)OnDraw).Method.DeclaringType;
#pragma warning restore CS0618
			if ( owner.IsAssignableFrom( legacyOwner ) ) owner = legacyOwner;
			callbacks = new DrawCallbacks( owner == typeof( Panel ) ? null : owner );
			_drawCallbacks.AddOrUpdate( GetType(), callbacks );
		}
		_drawCallbackOwner = callbacks.Owner;
		_hasDrawCallback = _drawCallbackOwner is not null;
	}

	internal Matrix RenderTransform => GlobalMatrixInverted ?? Matrix.Identity;
	internal float CachedRenderOpacity = 1.0f;
	internal BlendMode CachedOverrideBlendMode = BlendMode.Normal;

	/// <summary>
	/// Does nothing. Drawing is regenerated on every command-list build, so there is no dirty state to mark.
	/// </summary>
	[Obsolete( "Drawing is regenerated every frame. This does nothing." )]
	public void MarkRenderDirty()
	{
	}

	/// <summary>
	/// Legacy custom drawing hook. Prefer overriding <see cref="OnDraw(Painter)"/> and using its supplied painter.
	/// <example>
	/// <code>
	/// public override void OnDraw()
	/// {
	///     var r = Box.RectInner;
	///     Draw.Rect( r, Color.Blue.WithAlpha( 0.2f ), cornerRadius: 4 );
	///     Draw.Text( "Score: 100", r, 16, Color.White, TextFlag.Center );
	/// }
	/// </code>
	/// </example>
	/// </summary>
	[Obsolete( "Override OnDraw(Painter painter) and use the supplied Painter instead." )]
	public virtual void OnDraw()
	{
	}

	/// <summary>
	/// Draws this panel when its render command list is built. Coordinates start at (0, 0); painter.Bounds is the panel's size.
	/// The default implementation calls OnDraw().
	/// </summary>
#pragma warning disable CS0618 // Preserve dispatch to existing parameterless overrides.
	public virtual void OnDraw( Painter painter ) => OnDraw();
#pragma warning restore CS0618

	[Obsolete( "Override OnDraw(Painter painter) instead." )]
	public virtual void DrawContent( ref RenderState state )
	{
	}

	[Obsolete( "Override OnDraw(Painter painter) instead." )]
	public virtual void DrawBackground( ref RenderState state )
	{
	}

}
