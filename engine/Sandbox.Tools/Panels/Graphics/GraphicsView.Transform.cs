using System;
using System.Numerics;

namespace Editor;

public partial class GraphicsView
{
	readonly ScrollBarPair _bars;

	// The view shows the scene through this, and then scrolled by the bars, which work even where they aren't shown
	Matrix3x2 _transform = Matrix3x2.Identity;

	// Where the scene goes along an axis it's too small to fill
	int _indentX;
	int _indentY;

	Rect _sceneRect;
	bool _hasSceneRect;

	// The room there was when the bars were last set up, and what was asked to be in the middle of it if nothing moved since
	LayoutSize _area;
	Vector2? _center;
	bool _settingRange;

	/// <summary>
	/// How the scene stays put when <see cref="GraphicsView.Scale"/> and the like change.
	/// </summary>
	public enum ViewportAnchorType
	{
		/// <summary>
		/// It doesn't: the scroll bars stay as they are.
		/// </summary>
		NoAnchor,

		/// <summary>
		/// The middle of the view stays where it is.
		/// </summary>
		AnchorViewCenter,

		/// <summary>
		/// What's under the mouse stays there.
		/// </summary>
		AnchorUnderMouse
	}

	/// <summary>
	/// What stays in the same place in the view when it's zoomed or turned.
	/// </summary>
	public ViewportAnchorType TransformAnchor { get; set; }

	/// <summary>
	/// The part of the scene that can be scrolled to. Anywhere there's been an item, until it's set.
	/// </summary>
	public Rect SceneRect
	{
		get
		{
			if ( !_hasSceneRect ) GrowSceneRect();
			return _sceneRect;
		}
		set
		{
			_hasSceneRect = value.Width != 0 || value.Height != 0;
			if ( _sceneRect == value ) return;

			_sceneRect = value;
			UpdateScrollRange();
		}
	}

	void GrowSceneRect()
	{
		var bounds = Scene.ItemsBounds;
		if ( _sceneRect.Width == 0 && _sceneRect.Height == 0 ) _sceneRect = bounds;
		else if ( bounds.Width != 0 || bounds.Height != 0 ) _sceneRect.Add( bounds );
	}

	/// <summary>
	/// Whether there's a scroll bar along the bottom.
	/// </summary>
	public ScrollbarMode HorizontalScrollbar
	{
		get => _bars.HorizontalMode;
		set => _bars.HorizontalMode = value;
	}

	/// <summary>
	/// Whether there's a scroll bar down the right.
	/// </summary>
	public ScrollbarMode VerticalScrollbar
	{
		get => _bars.VerticalMode;
		set => _bars.VerticalMode = value;
	}

	/// <summary>
	/// Room for the whole scene, up to most of the screen.
	/// </summary>
	private protected override LayoutSize BaseSizeHint()
	{
		var scene = SceneMath.Bounds( SceneRect, _transform ).Size;
		return (LayoutSize)Vector2.Min( scene, ScreenGeometry.Size * 0.75f );
	}

	private protected override LayoutSize BaseMinimumSizeHint() => _bars.MinimumSize;

	/// <summary>
	/// It was resized: what was in the middle stays there.
	/// </summary>
	private protected override void ArrangeParts( bool contentsChanged )
	{
		if ( _area == _bars.Area )
		{
			_bars.Arrange();
			if ( _area == _bars.Area ) return;
		}

		CenterOn( _center ?? MapToScene( (Vector2)_area * 0.5f ) );
	}

	/// <summary>
	/// Let the bars go as far as the scene does, and show the ones that are needed.
	/// </summary>
	void UpdateScrollRange()
	{
		if ( _settingRange || _bars is null || Scene is null ) return;
		_settingRange = true;

		var scene = SceneMath.Bounds( SceneRect, _transform );
		SetScrollRange( scene, _bars.LargestArea.AtLeast( default ) );

		// A bar takes room from the other one, which can make that needed too
		for ( var i = 0; i < 3; i++ )
		{
			_bars.Arrange();
			if ( _bars.Area == _area ) break;
			SetScrollRange( scene, _bars.Area );
		}

		_settingRange = false;
		OnViewChanged();
	}

	void SetScrollRange( in Rect scene, LayoutSize area )
	{
		_area = area;
		_indentX = SetScrollRange( _bars.Horizontal, scene.Left, scene.Right, area.Width );
		_indentY = SetScrollRange( _bars.Vertical, scene.Top, scene.Bottom, area.Height );
	}

	static int SetScrollRange( ScrollBar bar, float start, float end, int room )
	{
		var least = (int)MathF.Round( start );
		var most = (int)MathF.Round( end - room );
		var fits = least >= most;

		bar.Minimum = fits ? 0 : least;
		bar.Maximum = fits ? 0 : most;
		bar.PageStep = room;
		bar.SingleStep = Math.Max( room / 20, 1 );

		return fits ? (int)MathF.Round( (room - start - end) * 0.5f ) : 0;
	}

	void OnScrolled()
	{
		if ( !_settingRange ) OnViewChanged();
	}

	/// <summary>
	/// Something else is in view, or it's somewhere else.
	/// </summary>
	void OnViewChanged()
	{
		_center = null;
		_viewCurrent = false;
		_itemsChanged = true;
		RequestRefresh();
		Update();
	}

	bool _viewCurrent;
	Matrix3x2 _viewFromScene;
	Matrix3x2 _sceneFromView;

	void UpdateViewTransform()
	{
		if ( _viewCurrent ) return;
		_viewCurrent = true;

		_viewFromScene = _transform;
		_viewFromScene.Translation += new System.Numerics.Vector2( _indentX - _bars.Horizontal.Value, _indentY - _bars.Vertical.Value );
		if ( !Matrix3x2.Invert( _viewFromScene, out _sceneFromView ) ) _sceneFromView = default;
	}

	/// <summary>
	/// From the scene's coordinates to the view's.
	/// </summary>
	internal Matrix3x2 ViewFromScene
	{
		get
		{
			UpdateViewTransform();
			return _viewFromScene;
		}
	}

	/// <summary>
	/// From the view's coordinates to the scene's.
	/// </summary>
	internal Matrix3x2 SceneFromView
	{
		get
		{
			UpdateViewTransform();
			return _sceneFromView;
		}
	}

	Vector2 MapToScene( Vector2 position ) => System.Numerics.Vector2.Transform( position, SceneFromView );

	/// <summary>
	/// Where something in the view is in the scene.
	/// </summary>
	public Vector2 ToScene( Vector2 pos ) => MapToScene( pos );

	/// <summary>
	/// Where a rectangle in the view is in the scene. Only its position changes, not its size.
	/// </summary>
	public Rect ToScene( Rect pos ) { pos.Position = ToScene( pos.Position ); return pos; }

	/// <summary>
	/// Where something in the scene is in the view.
	/// </summary>
	public Vector2 FromScene( Vector2 pos ) => System.Numerics.Vector2.Transform( pos, ViewFromScene );

	/// <summary>
	/// Where a rectangle in the scene is in the view. Only its position changes, not its size.
	/// </summary>
	public Rect FromScene( Rect pos ) { pos.Position = FromScene( pos.Position ); return pos; }

	/// <summary>
	/// Where in the scene is the view currently centered.
	/// </summary>
	public Vector2 Center
	{
		get => ToScene( Size * 0.5f );
		set => CenterOn( value );
	}

	/// <summary>
	/// Scroll to put a position in the scene in the middle, or as near as <see cref="SceneRect"/> lets it be.
	/// </summary>
	public void CenterOn( Vector2 center )
	{
		if ( _area != _bars.Area ) UpdateScrollRange();

		var position = System.Numerics.Vector2.Transform( center, _transform );
		if ( !float.IsFinite( position.X ) || !float.IsFinite( position.Y ) ) return;

		_bars.Horizontal.Value = (int)(position.X - _area.Width * 0.5f);
		_bars.Vertical.Value = (int)(position.Y - _area.Height * 0.5f);
		_center = center;
	}

	/// <summary>
	/// Zoom and scroll so a rectangle in the scene fills the view.
	/// </summary>
	public void FitInView( Rect rect )
	{
		const int margin = 2;

		if ( _area != _bars.Area ) UpdateScrollRange();
		var room = (Vector2)_area - margin * 2;
		if ( rect.Width <= 0 || rect.Height <= 0 || room.x <= 0 || room.y <= 0 ) return;

		// It's what it's turned to that has to fit
		var size = SceneMath.Bounds( rect, Matrix3x2.CreateRotation( _rotate * MathF.PI / 180 ) ).Size;
		_scale = room / size;
		BuildTransform();
		CenterOn( rect.Center );
	}

	Vector2 _scale = 1;

	/// <summary>
	/// How far it's zoomed in: 2 is twice as big. Forgets any <see cref="Translate"/>.
	/// </summary>
	public Vector2 Scale
	{
		get => _scale;
		set
		{
			_scale = value;
			BuildTransform();
		}
	}

	float _rotate;

	/// <summary>
	/// How far the scene is turned, in clockwise degrees.
	/// </summary>
	public float Rotation
	{
		get => _rotate;
		set
		{
			_rotate = value;
			BuildTransform();
		}
	}

	/// <summary>
	/// The least <see cref="Zoom"/> zooms out to.
	/// </summary>
	public float MinZoom { get; set; } = 0.1f;

	/// <summary>
	/// The most <see cref="Zoom"/> zooms in to.
	/// </summary>
	public float MaxZoom { get; set; } = 5.0f;

	/// <summary>
	/// Zoom in or out, keeping what's at a position in the view there.
	/// </summary>
	public void Zoom( float adjust, Vector2 viewpos )
	{
		_scale *= adjust;
		_scale = _scale.Clamp( MinZoom, MaxZoom );

		var before = ToScene( viewpos );
		SetTransform( Matrix3x2.CreateScale( _scale ) );
		var delta = ToScene( viewpos ) - before;
		SetTransform( Matrix3x2.CreateTranslation( delta ) * _transform );
	}

	/// <summary>
	/// Move the scene in the view, by a distance in the scene.
	/// </summary>
	public void Translate( Vector2 delta )
	{
		if ( delta.Length <= 0.001f )
			return;

		var old = TransformAnchor;
		TransformAnchor = ViewportAnchorType.NoAnchor;
		SetTransform( Matrix3x2.CreateTranslation( delta ) * _transform );
		TransformAnchor = old;
	}

	void BuildTransform()
	{
		SetTransform( Matrix3x2.CreateRotation( _rotate * MathF.PI / 180 ) * Matrix3x2.CreateScale( _scale ) );
	}

	void SetTransform( in Matrix3x2 transform )
	{
		if ( _transform == transform ) return;

		var anchor = TransformAnchor;
		if ( anchor == ViewportAnchorType.AnchorUnderMouse && !IsUnderMouse ) anchor = ViewportAnchorType.AnchorViewCenter;

		var middle = (Vector2)_area * 0.5f;
		var fixedPoint = anchor == ViewportAnchorType.AnchorUnderMouse ? MapToScene( _mouse ) : _center ?? MapToScene( middle );

		_transform = transform;
		UpdateScrollRange();

		if ( anchor == ViewportAnchorType.AnchorViewCenter ) CenterOn( fixedPoint );
		else if ( anchor == ViewportAnchorType.AnchorUnderMouse ) CenterOn( fixedPoint + MapToScene( middle ) - MapToScene( _mouse ) );
	}
}
