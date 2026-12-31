using System;
using System.Numerics;

namespace Editor;

/// <summary>
/// Something in a <see cref="Editor.GraphicsView"/>: it draws itself, can take the mouse and keyboard, and holds other
/// items, which move with it.
/// </summary>
public abstract partial class GraphicsItem : IValid
{
	// Can be taken out of while it's being gone through
	HashSet<GraphicsItem> _children;

	GraphicsItem _parent;
	GraphicsScene _scene;
	bool _destroyed;

	/// <summary>
	/// The items in this one.
	/// </summary>
	public IEnumerable<GraphicsItem> Children => _children?.AsEnumerable() ?? Enumerable.Empty<GraphicsItem>();

	internal GraphicsItem()
	{

	}

	/// <summary>
	/// An item in another, or one to <see cref="GraphicsView.Add(GraphicsItem)"/> to a view.
	/// </summary>
	public GraphicsItem( GraphicsItem parent = null )
	{
		Parent = parent;
	}

	/// <summary>
	/// The view this is in, once it's in one.
	/// </summary>
	public GraphicsView GraphicsView => Scene?.View;

	internal GraphicsScene Scene => _parent is not null ? _parent.Scene : _scene;

	/// <summary>
	/// Put this in a scene by itself, or take it out with null.
	/// </summary>
	internal void SetScene( GraphicsScene scene )
	{
		if ( _scene == scene ) return;

		if ( _parent is null ) _scene?.Roots.Remove( this );
		_scene = scene;
		if ( _parent is null ) _scene?.Roots.Add( this );
	}

	/// <summary>
	/// The item this one is in. Its position is relative to that.
	/// </summary>
	public GraphicsItem Parent
	{
		get => _parent;
		set
		{
			if ( _parent == value ) return;

			// Without a parent it stays in the scene, by itself
			var scene = Scene;
			scene?.OnItemsChanged();

			if ( _parent is { } old )
			{
				old._children.Remove( this );
				old.Stack.Remove( this );
			}
			else
			{
				_scene?.Roots.Remove( this );
			}

			_parent = value;

			if ( value is not null )
			{
				(value._children ??= new()).Add( this );
				value.Stack ??= new();
				value.Stack.Add( this );
				_scene = null;
				if ( value.Scene != scene ) scene?.Forget( this );
			}
			else
			{
				_scene = scene;
				_scene?.Roots.Add( this );
			}

			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// The children in the order they're drawn.
	/// </summary>
	internal ItemStack Stack { get; private set; }

	/// <summary>
	/// Destroy this and everything in it. Only this hears about it with <see cref="OnDestroy"/>.
	/// </summary>
	public void Destroy()
	{
		if ( _destroyed ) return;

		OnDestroy();
		if ( _destroyed ) return;

		var scene = Scene;
		scene?.Forget( this );
		Parent = null;
		SetScene( null );
		Shutdown();
		scene?.OnItemsChanged();
	}

	/// <summary>
	/// Called when this is about to be destroyed.
	/// </summary>
	protected virtual void OnDestroy()
	{

	}

	/// <summary>
	/// Stop being valid, along with everything in it.
	/// </summary>
	internal virtual void Shutdown()
	{
		_destroyed = true;
		if ( _children is null ) return;

		foreach ( var child in _children )
			child.Shutdown();

		_children = null;
		Stack = null;
	}

	bool IValid.IsValid => IsValid;

	/// <summary>
	/// False once it's been destroyed.
	/// </summary>
	public bool IsValid => !_destroyed;

	//
	// Geometry
	//

	Vector2 _position;
	float _rotation;
	float _scale = 1;

	/// <summary>
	/// Where the handle of this is in its parent, or in the scene.
	/// </summary>
	public Vector2 Position
	{
		get => _position;
		set
		{
			if ( _position == value ) return;

			_position = value;
			Scene?.OnItemsChanged();
			OnPositionChanged();
		}
	}

	/// <summary>
	/// Where the handle of this is in the view, whatever it's in.
	/// </summary>
	public Vector2 ViewPosition => GraphicsView.FromScene( ToScene( 0 ) );

	/// <summary>
	/// The middle, if the handle is at the top left.
	/// </summary>
	public Vector2 Center => Position + Size * 0.5f;

	/// <summary>
	/// The size, at 0,0. What <see cref="OnPaint"/> draws in.
	/// </summary>
	public Rect LocalRect => new( 0, Size );

	/// <summary>
	/// The position and size at once.
	/// </summary>
	public Rect SceneRect
	{
		get => new( Position, Size );
		set
		{
			Position = value.Position;
			Size = value.Size;
		}
	}

	/// <summary>
	/// Clockwise degrees around the handle.
	/// </summary>
	public float Rotation
	{
		get => _rotation;
		set
		{
			if ( _rotation == value ) return;
			_rotation = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// How many times its size it is, growing from the handle.
	/// </summary>
	public float Scale
	{
		get => _scale;
		set
		{
			if ( _scale == value ) return;
			_scale = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// The outer bounds of the item as a rectangle; all painting must be restricted to inside an item's bounding rect.
	/// </summary>
	public virtual Rect BoundingRect => new( -HandlePosition * Size, Size );

	/// <summary>
	/// How big it is.
	/// </summary>
	public virtual Vector2 Size
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// How wide it is.
	/// </summary>
	public float Width
	{
		get => Size.x;
		set => Size = Size.WithX( value );
	}

	/// <summary>
	/// How tall it is.
	/// </summary>
	public float Height
	{
		get => Size.y;
		set => Size = Size.WithY( value );
	}

	/// <summary>
	/// 0,0 means top left, 1,1 means bottom right
	/// </summary>
	public virtual Vector2 HandlePosition
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// From this item's coordinates to its parent's.
	/// </summary>
	internal Matrix3x2 ParentTransform
	{
		get
		{
			if ( _rotation == 0 && _scale == 1 ) return Matrix3x2.CreateTranslation( _position );

			var transform = Matrix3x2.CreateRotation( _rotation * MathF.PI / 180 );
			transform *= _scale;
			transform.Translation = _position;
			return transform;
		}
	}

	/// <summary>
	/// From this item's coordinates to the scene's.
	/// </summary>
	internal Matrix3x2 SceneTransform
	{
		get
		{
			var transform = ParentTransform;
			for ( var parent = _parent; parent is not null; parent = parent._parent ) transform *= parent.ParentTransform;
			return transform;
		}
	}

	/// <summary>
	/// Usually called before resizing items so they paint properly.
	/// </summary>
	public void PrepareGeometryChange()
	{
		if ( IsValid ) Scene?.OnItemsChanged();
	}

	/// <summary>
	/// From this item's coordinates, where the handle is 0,0, to the scene's.
	/// </summary>
	public Vector2 ToScene( Vector2 pos )
	{
		for ( var item = this; item is not null; item = item._parent ) pos = item.ToParent( pos );
		return pos;
	}

	/// <summary>
	/// From the scene's coordinates to this item's, where the handle is 0,0.
	/// </summary>
	public Vector2 FromScene( Vector2 pos )
	{
		if ( _parent is not null ) pos = _parent.FromScene( pos );
		return FromParent( pos );
	}

	/// <summary>
	/// From this item's coordinates to its parent's.
	/// </summary>
	public Vector2 ToParent( Vector2 pos )
	{
		if ( _rotation == 0 && _scale == 1 ) return pos + _position;
		return System.Numerics.Vector2.Transform( pos, ParentTransform );
	}

	/// <summary>
	/// From the parent's coordinates to this item's.
	/// </summary>
	public Vector2 FromParent( Vector2 pos )
	{
		if ( _rotation == 0 && _scale == 1 ) return pos - _position;
		return Matrix3x2.Invert( ParentTransform, out var inverse ) ? System.Numerics.Vector2.Transform( pos, inverse ) : default;
	}

	/// <summary>
	/// From this item's coordinates to another's.
	/// </summary>
	public Vector2 ToItem( GraphicsItem item, Vector2 pos ) => item.FromScene( ToScene( pos ) );

	/// <summary>
	/// From another item's coordinates to this one's.
	/// </summary>
	public Vector2 FromItem( GraphicsItem item, Vector2 pos ) => FromScene( item.ToScene( pos ) );

	/// <summary>
	/// Called when <see cref="Position"/> has changed.
	/// </summary>
	protected virtual void OnPositionChanged()
	{

	}

	//
	// Stacking and clipping
	//

	/// <summary>
	/// Items in the same parent are drawn from the lowest to the highest, and then in the order they were added. Below
	/// zero is behind the parent.
	/// </summary>
	public float ZIndex
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			(_parent is not null ? _parent.Stack : _scene?.Roots)?.Reorder( this );
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// Counts up as items are added to anything, to keep them in that order.
	/// </summary>
	internal long Order { get; set; }

	/// <summary>
	/// Keep the items in this inside its <see cref="BoundingRect"/>.
	/// </summary>
	public bool ClipChildren
	{
		get;
		set
		{
			field = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <summary>
	/// Keep what this draws inside its <see cref="BoundingRect"/>.
	/// </summary>
	public bool Clip
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	//
	// Painting
	//

	/// <summary>
	/// Redraw this before the next frame.
	/// </summary>
	public void Update() => GraphicsView?.Update();

	/// <summary>
	/// Draw this, in <see cref="LocalRect"/>.
	/// </summary>
	protected virtual void OnPaint()
	{

	}

	internal void SendPaint() => Guard.Run( this, static x => x.OnPaint() );

	/// <summary>
	/// Keep a property of this in step with something else.
	/// </summary>
	public Sandbox.Bind.Builder Bind( string targetName )
	{
		var bb = new Sandbox.Bind.Builder
		{
			system = Sandbox.Internal.GlobalToolsNamespace.BindSystem
		};

		return bb.Set( this, targetName );
	}
}
