using Sandbox.Rendering;

namespace Sandbox.UI;

public partial class Panel
{
	/// <summary>
	/// Called by RootPanel and parent panels to record this panel and its children into the frame.
	/// Enters the panel destination, applies effects and optional layer rendering, then draws its background,
	/// content, inset shadows and outline before traversing children.
	/// </summary>
	internal void Render( Painter painter, ref RootPanel.FrameStats stats )
	{
		if ( ComputedStyle is null || !IsVisible )
		{
			stats.PanelsCulled++;
			return;
		}

		// An unchanged subtree replays what it recorded last frame
		if ( PanelRecording.Current is not { } recording || !WantsSubtreeRecording )
		{
			RenderRecorded( painter, ref stats );
			return;
		}

		// A large subtree that stopped changing draws from a list of its own, which is inserted while it stays unchanged
		if ( recording.WantsRetained( this, painter ) )
		{
			if ( !recording.TryInsertRetained( this, painter, ref stats ) ) RenderRetained( recording, painter, ref stats );
			return;
		}

		if ( recording.TryReplay( this, painter, ref stats ) ) return;

		var capture = recording.BeginSubtree( this, painter, in stats );
		RenderRecorded( painter, ref stats );
		recording.EndSubtree( this, painter, in capture, in stats );
	}

	/// <summary>
	/// Called by Render to record this subtree into its retained list, begun where <paramref name="painter"/> draws, and
	/// insert the list there.
	/// </summary>
	void RenderRetained( PanelRecording recording, Painter painter, ref RootPanel.FrameStats stats )
	{
		var kept = recording.BeginRetained( this, painter );
		using ( var child = kept.Context.BeginInherited( painter.RecordingContext ) )
		{
			var capture = recording.BeginSubtree( this, child, in stats );
			RenderRecorded( child, ref stats );
			recording.EndSubtree( this, child, in capture, in stats );
			recording.EndRetained( this, in capture );
		}

		painter.Batcher.InsertRetained( kept.List );
	}

	/// <summary>
	/// Called by Render to record this visible panel and its children.
	/// </summary>
	void RenderRecorded( Painter painter, ref RootPanel.FrameStats stats )
	{
		stats.Panels++;
		using var scope = EnterDestination( painter );
		painter = scope.Painter;

		var layered = HasPanelLayer;
		var layer = default( Painter.TargetScope );
		if ( layered )
		{
			stats.LayerPanels++;
			var paint = _paintCache.Layer;
			// Roots executed outside the normal per-frame pass can skip frames, and manual ones scale opacity at execute time
			var root = FindRootPanel();
			var uncached = root is null || root.RenderedManually || root.IsWorldPanel;
			layer = uncached ? painter.Target( PanelLayerRTName, paint.Bounds, paint.Mips ) : painter.Target( PanelLayerRTName, paint.Bounds, paint.Mips, ref paint.Cache );
		}

		try
		{
			if ( !LayoutTree.IsInlineParticipant )
			{
				if ( HasBackdropFilter ) painter.FilterBackdrop( Box.Rect, _paintCache.Backdrop, _paintCache.OuterRadii, _paintCache.Background.Descriptor.BorderShapeData );
				if ( layered || this is RootPanel ) DrawShadows( inset: false, painter );
				DrawBackground( painter );
				DrawContent( painter );
				DrawShadows( inset: true, painter );
				DrawOutline( painter );
			}

			RenderChildren( painter, ref stats );
		}
		finally
		{
			if ( layered )
			{
				layer.Dispose();
				DrawLayer( painter );
			}
		}
	}

	/// <summary>
	/// Called by Render after the CSS background to invoke OnDraw and emit inline content in panel-local coordinates.
	/// Also dispatches IPanelDraw native commands and restores destination attributes afterward.
	/// </summary>
	void DrawContent( Painter painter )
	{
		if ( _hasDrawCallback || LayoutTree.HasInlineContent )
		{
			using ( var content = painter.WithContentOrigin( Box.Rect.Position ) )
			using ( var legacy = content.Painter.BindLegacy() )
			{
				try
				{
					if ( _hasDrawCallback )
					{
						using var cpu = ProfileServices.ScopesActive() ? ProfileCallbackScopes.ForType( ProfileScopeType, "OnDraw" ).Start() : default;
						OnDraw( content.Painter );
					}
					LayoutTree?.DrawInlineContent( content.Painter );
				}
				catch ( Exception e )
				{
					Log.Error( e );
				}
			}

			// Inline paragraphs draw text gathered from other panels, which nothing describes yet
			if ( PanelRecording.Current is { } recording )
			{
				if ( LayoutTree.HasInlineContent ) recording.DrewUncomparable();
				else recording.Drew( this );
			}
		}

		if ( this is IPanelDraw custom )
		{
			PanelRecording.Current?.DrewUncomparable();
			try
			{
				using var cpu = ProfileServices.ScopesActive() ? ProfileCallbackScopes.ForType( ProfileScopeType, "IPanelDraw.Draw" ).Start() : default;
				custom.Draw( painter.NativeCommands( objectSpace: true ) );
			}
			finally
			{
				painter.ApplyDestinationAttributes();
			}
		}
	}

	/// <summary>
	/// Called by Render to draw child shadows and non-fixed children in sorted order inside the child clip.
	/// Children that can't draw anything inside the clip, like rows scrolled out of view, are skipped whole.
	/// Draws scrollbars afterward; RootPanel handles fixed-position panels separately.
	/// </summary>
	void RenderChildren( Painter painter, ref RootPanel.FrameStats stats )
	{
		if ( !HasChildren ) return;
		SortRenderChildren();

		using ( ClipChildren( painter, _paintCache.ContentClipRect ) )
		{
			RenderChildShadows( painter );
			foreach ( var child in _renderChildren )
			{
				if ( child.IsFixed ) continue;

				if ( IsClippedAway( child ) )
				{
					stats.PanelsCulled++;
					continue;
				}

				child.Render( painter, ref stats );
			}
		}

		RenderScrollbars( painter, ref stats );
	}

	bool IsClippedAway( Panel child ) => _paintCache.ClipsChildren && child.PaintsOutside( _paintCache.ContentClipRect );

	/// <summary>
	/// Called by RenderChildren before child bodies so non-fixed sibling outset shadows are painted underneath them.
	/// </summary>
	void RenderChildShadows( Painter painter )
	{
		if ( _shadowChildren is null ) return;
		foreach ( var child in _shadowChildren )
		{
			if ( child.IsFixed || IsClippedAway( child ) ) continue;
			child.RenderShadow( painter );
		}
	}

	/// <summary>
	/// Called by parent shadow passes, RootPanel fixed overlays and scrollbar rendering to draw this panel's outset shadows in its destination.
	/// Skips inline and layered panels, whose shadows are handled by their own rendering paths.
	/// </summary>
	internal void RenderShadow( Painter painter )
	{
		if ( ComputedStyle is null || !IsVisible || LayoutTree.IsInlineParticipant || ComputedStyle.BoxShadow.Count == 0 ) return;
		if ( HasPanelLayer ) return;
		using var scope = EnterDestination( painter );
		DrawShadows( inset: false, scope.Painter );
	}

	/// <summary>
	/// Called by Render and RenderShadow to enter this panel's drawing destination.
	/// Combines inherited opacity and blend mode with the cached panel settings and applies its transform.
	/// </summary>
	Painter.DestinationScope EnterDestination( Painter painter )
	{
		CachedRenderOpacity = painter.InheritedOpacity * _paintCache.Opacity;
		CachedOverrideBlendMode = _paintCache.Blend ?? painter.InheritedBlendMode;
		return painter.WithDestination( _paintCache.Bounds, ScaleToScreen,
			CachedRenderOpacity, CachedOverrideBlendMode, RenderTransform, ComputedStyle.BackgroundPlaybackPaused );
	}

	/// <summary>
	/// Called by RenderChildren and scrollbar rendering to apply the panel's overflow clip in destination coordinates.
	/// Uses the cached inner corner radii and clip transform; returns an empty scope when overflow does not clip.
	/// </summary>
	internal Painter.DestinationClipScope ClipChildren( Painter painter, Rect clipRect )
	{
		if ( !_paintCache.ClipsChildren ) return default;

		return painter.ClipDestination( clipRect, _paintCache.InnerRadii, _paintCache.ClipTransform );
	}

	/// <summary>
	/// Called by Render after content and inset shadows to draw the CSS outline around the border box.
	/// Uses the layout-resolved width, color, offset and corner radii; skips transparent or zero-width outlines.
	/// </summary>
	internal void DrawOutline( Painter painter )
	{
		if ( _paintCache.OutlineColor.a <= 0 || _paintCache.OutlineWidth <= 0 ) return;
		painter.Outline( Box.Rect, _paintCache.OutlineColor, _paintCache.OutlineWidth, _paintCache.OuterRadii, _paintCache.OutlineOffset );
	}

	/// <summary>
	/// Called by Render before content to draw the cached CSS background and border when the panel has either.
	/// </summary>
	void DrawBackground( Painter painter )
	{
		if ( HasBackground ) DrawBackgroundBox( painter, in _paintCache.Background );
	}

	/// <summary>
	/// Called by Image, SvgPanel and ScenePanel from OnDraw(Painter) to draw their texture without a content cache.
	/// Resolves sizing, position, tint, filtering and rounded clipping from the current style, draws in local coordinates,
	/// and restores the caller's Painter state. CSS borders remain in the separate background pass.
	/// </summary>
	public void DrawTexture( Painter painter, Texture texture, Length defaultSize )
	{
		if ( !texture.IsValid() || ComputedStyle is not { } style ) return;

		var rect = new Rect( Vector2.Zero, Box.Rect.Size );
		if ( rect.Width <= 0 || rect.Height <= 0 ) return;

		var tile = ImageRect.Calculate( new ImageRect.Input
		{
			Image = texture,
			PanelRect = rect,
			ScaleToScreen = ScaleToScreen,
			DefaultSize = defaultSize,
			ImageSizeX = style.BackgroundSizeX is { } sizeX && sizeX.Unit != LengthUnit.Undefined ? sizeX : defaultSize,
			ImageSizeY = style.BackgroundSizeY is { } sizeY && sizeY.Unit != LengthUnit.Undefined ? sizeY : defaultSize,
			ImagePositionX = style.BackgroundPositionX,
			ImagePositionY = style.BackgroundPositionY
		} ).Rect;

		if ( tile.z <= 0 || tile.w <= 0 ) return;

		var filter = style.ImageRendering switch
		{
			ImageRendering.Point => FilterMode.Point,
			ImageRendering.Bilinear => FilterMode.Bilinear,
			ImageRendering.Trilinear => FilterMode.Trilinear,
			_ => FilterMode.Anisotropic
		};

		using var scope = painter.Scope();
		painter.Stroke = Stroke.None;
		var border = Box.Border;
		var inset = GetBackgroundClipInset( style.BackgroundClip ?? BackgroundClip.BorderBox );

		painter.ClipFill( new Vector4( MathF.Max( border.Left, inset.x ), MathF.Max( border.Top, inset.y ),
			MathF.Max( border.Right, inset.z ), MathF.Max( border.Bottom, inset.w ) ) );

		painter.Fill = Fill.Image( texture, style.BackgroundTint.Value, tile.z, tile.w, tile.x, tile.y,
			style.BackgroundRepeat ?? BackgroundRepeat.Repeat, filter )
			.WithRotation( style.BackgroundAngle.Value.GetPixels( 1 ) * (180 / MathF.PI) );

		var radii = style.GetBorderRadii( rect );
		painter.DrawRect( rect, radii, style.BorderShape );
	}

	/// <summary>
	/// Called by DrawBackground to submit the cached CSS box without inheriting custom callback drawing state.
	/// For background-clip: text, draws the border once and masks separate background fills to visible labels.
	/// </summary>
	void DrawBackgroundBox( Painter painter, in PaintCache.ImagePlacement image )
	{
		if ( !image.HasFill && !_paintCache.HasBorder ) return;

		ref readonly var descriptor = ref image.Descriptor;
		if ( !_paintCache.ClipsBackgroundToText )
		{
			painter.Rect( in descriptor );
			return;
		}

		if ( _paintCache.HasBorder )
		{
			var border = descriptor with
			{
				Color = Color.Transparent,
				BackgroundImage = null,
				BackgroundGradient = default,
				BackgroundTint = Color.Transparent,
				BackgroundBlendMode = BlendMode.Normal,
				BackgroundClip = BackgroundClip.BorderBox,
				BackgroundClipInset = default
			};
			painter.Rect( in border );
		}

		if ( !image.HasFill ) return;

		// Nested clip owners each fill the same labels, but the outermost one draws their effects, under every fill
		bool drawEffects = !HasTextClipFillAbove();

		FillTextClipLabels( this, painter, in descriptor, drawEffects );
	}

	/// <summary>
	/// Fill the background through the text mask of <paramref name="panel"/> and every label below it, in tree order.
	/// Walks the child lists directly: this runs each frame the panel paints, and the descendant iterators allocated one
	/// enumerator per panel in the subtree.
	/// </summary>
	void FillTextClipLabels( Panel panel, Painter painter, in Painter.BoxDescriptor descriptor, bool drawEffects )
	{
		if ( panel is Label label && label.IsVisible && label.VisualRoot == VisualRoot && label.GetTextMask( out var texture, out var rect ) )
		{
			// Shadows and outlines aren't part of the mask, they go under the fill like normal text
			if ( drawEffects ) label.DrawTextEffects( painter, CachedOverrideBlendMode, CachedRenderOpacity );

			var fill = descriptor with
			{
				BackgroundClip = BackgroundClip.Text,
				BackgroundClipInset = default,
				TextMask = texture,
				TextMaskRect = new Vector4( rect.Left - descriptor.Rect.Left, rect.Top - descriptor.Rect.Top, rect.Width, rect.Height ),
				Stroke = default,
				BorderImage = default
			};
			painter.Rect( in fill );
		}

		var children = panel._children;
		if ( children is null ) return;
		for ( int i = 0; i < children.Count; i++ )
		{
			if ( children[i] is { } child ) FillTextClipLabels( child, painter, in descriptor, drawEffects );
		}
	}

	/// <summary>
	/// A visual ancestor fills its background through the text masks too, so it has already drawn our labels' effects.
	/// </summary>
	bool HasTextClipFillAbove()
	{
		for ( var panel = VisualParent; panel is not null; panel = panel.VisualParent )
		{
			if ( panel.HasBackground && panel._paintCache.ClipsBackgroundToText && panel._paintCache.Background.HasFill && panel.LayoutTree?.IsInlineParticipant != true )
				return true;
		}

		return false;
	}

	/// <summary>
	/// Used by paint-cache layout and DrawTexture to resolve CSS background clipping.
	/// Returns border-box insets ordered left, top, right, bottom, adding padding for content-box clipping.
	/// </summary>
	Vector4 GetBackgroundClipInset( BackgroundClip clip )
	{
		if ( clip == BackgroundClip.BorderBox || clip == BackgroundClip.Text )
			return Vector4.Zero;

		var inset = Box.Border;
		if ( clip == BackgroundClip.ContentBox ) inset += Box.Padding;

		return new Vector4( inset.Left, inset.Top, inset.Right, inset.Bottom );
	}

	/// <summary>
	/// Called by Render for inset shadows and root/layer outset shadows, and by RenderShadow for ordinary outset shadows.
	/// Draws matching CSS box-shadow entries around the border box or inside the padding box using layout-resolved radii.
	/// </summary>
	internal void DrawShadows( bool inset, Painter painter )
	{
		var shadows = ComputedStyle.BoxShadow;
		var c = shadows.Count;

		if ( c == 0 )
			return;

		var rect = Box.Rect;
		var radii = _paintCache.OuterRadii;

		// Outset shadows live outside the border box, inset ones inside the padding box
		if ( inset )
		{
			radii = _paintCache.InnerRadii;
			rect = Box.ClipRect;
		}

		for ( int i = 0; i < c; i++ )
		{
			var shadow = shadows[i];
			if ( shadow.Inset != inset ) continue;
			if ( shadow.Color.a <= 0 ) continue;

			painter.RectShadow( rect, radii, color: shadow.Color, blur: shadow.Blur, spread: shadow.Spread, offset: new Vector2( shadow.OffsetX, shadow.OffsetY ), inset: inset );
		}
	}
}
