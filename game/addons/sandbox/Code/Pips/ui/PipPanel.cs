using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// A screen pip that selects a world object or opens its object actions.
/// </summary>
public class PipPanel : Panel
{
	/// <summary>
	/// A pip is visible when its world anchor is closer than this to the camera.
	/// </summary>
	public const float MaxDistance = 500f;

	readonly Inspector _inspector;
	readonly Label _icon;
	PipCallout _caption;
	readonly List<PipOption> _options = [];
	readonly List<PipWirePort> _inputs = [];
	bool _selected;
	PipWirePort _inputSource;
	bool _connectedInputsOnly;
	GameObject _group;
	Panel _pickArea;
	float _pickAreaScale;
	Vector2? _drawPosition;
	Component _component;
	readonly List<(Component Source, BBox MeshBounds)> _visuals = [];
	Vector2 _anchor;
	Vector2 _offset;

	internal GameObject Target { get; }
	internal float Radius { get; private set; }
	internal Vector2 Center { get; private set; }
	internal Vector2 Push { get; set; }
	internal Vector2 TieBreaker { get; }
	internal PipCallout Caption => _caption;
	internal IReadOnlyList<PipOption> Options => _options;
	internal IReadOnlyList<PipWirePort> Inputs => _inputs;
	internal bool ShowCaption { get; private set; }
	internal bool Nearby { get; set; }
	internal bool PreviewOnly { get; private set; }

	/// <summary>
	/// Creates a standalone icon for a component and routes clicks to the inspector.
	/// </summary>
	public PipPanel( Panel parent, Component c, Inspector i ) : this( parent, c.GameObject )
	{
		_inspector = i;
		AddClass( "standalone" );
		RefreshAnchor( c );
	}

	internal PipPanel( Panel parent, GameObject target ) : base( parent )
	{
		Target = target;
		_icon = AddChild<IconPanel>( "icon" );
		var angle = target.Id.GetHashCode() * 0.001f;
		TieBreaker = new Vector2( MathF.Cos( angle ), MathF.Sin( angle ) );
	}

	internal void RefreshAnchor( Component component )
	{
		_component = component;
		_visuals.Clear();
		CollectVisuals( Target );
		if ( Parent is PipOverlay )
		{
			_pickArea ??= AddChild<Panel>( "pick-area" );
			_caption ??= new PipCallout( this, "pip-caption" );
			_caption.Caption.Text = component.IsValid() ? SignalSystem.GetComponentTitle( component ) : LocalizedText.Resolve( Target.Name );
		}

		UpdateAppearance( component );
	}

	void CollectVisuals( GameObject obj )
	{
		foreach ( var source in obj.Components.GetAll() )
		{
			if ( !source.IsValid() || !source.Active ) continue;

			if ( source is ModelRenderer renderer && renderer.SceneObject is { } sceneObject && sceneObject.IsValid()
				&& sceneObject.RenderingEnabled && !sceneObject.Flags.ExcludeGameLayer && renderer.Tint.a > 0 && sceneObject.Model is { } model )
			{
				_visuals.Add( (renderer, model.Bounds) );
			}
			else if ( source is MeshComponent { HideInGame: false, Model: { } mesh } polygon && polygon.RenderType != ModelRenderer.ShadowRenderType.ShadowsOnly && polygon.Color.a > 0 )
			{
				_visuals.Add( (polygon, mesh.Bounds) );
			}
		}

		foreach ( var child in obj.Children )
		{
			// Attached props and seated players have their own selectable roots.
			if ( child.Active && child.NetworkMode != NetworkMode.Object )
				CollectVisuals( child );
		}
	}

	Vector3 GetVisualCenter()
	{
		BBox? combined = null;
		foreach ( var (source, meshBounds) in _visuals )
		{
			if ( !source.IsValid() || !source.Active ) continue;

			// A posed model supplies its own world bounds. Rigid parts follow their drawn transforms.
			var bounds = source switch
			{
				SkinnedModelRenderer skinned => skinned.Bounds,
				ModelRenderer renderer when renderer.SceneObject.IsValid() => meshBounds.Transform( renderer.SceneObject.Transform ),
				_ => meshBounds.Transform( source.WorldTransform )
			};
			if ( !bounds.Size.IsFinite ) continue;
			combined = combined?.AddBBox( bounds ) ?? bounds;
		}

		return combined?.Center ?? Target.WorldPosition;
	}

	void UpdateAppearance( Component component )
	{
		var type = component.IsValid() ? TypeLibrary.GetType( component.GetType() ) : null;
		var role = type?.GetAttribute<Pip>( true );

		// A physical object already has a pip at its bounds center. Only borrow the
		// entity's appearance, so adding a wheel never creates a second pip.
		if ( type is null )
		{
			foreach ( var candidate in Target.Components.GetAll() )
			{
				if ( !candidate.IsValid() || !candidate.Enabled ) continue;

				var candidateType = TypeLibrary.GetType( candidate.GetType() );
				role = candidateType?.GetAttribute<Pip>( true );
				if ( role is null ) continue;

				type = candidateType;
				break;
			}
		}

		_icon.Text = (component as IPip)?.PipIcon ?? type?.Icon ?? (component.IsValid() ? "info" : "deployed_code");
		Style.BackgroundColor = role?.Category switch
		{
			PipCategory.Motion => new Color32( 121, 231, 151 ),
			PipCategory.Control => new Color32( 255, 202, 108 ),
			PipCategory.Device => new Color32( 130, 204, 255 ),
			_ => Color.White
		};
	}

	internal bool Project( CameraComponent camera, Vector2 viewport, bool pinToScreen = false )
	{
		var visible = Target.IsValid();
		if ( visible )
		{
			Radius = Box.Rect.Width * ScaleFromScreen * 0.5f;
			var anchor = GetVisualCenter();
			var pixels = camera.PointToScreenPixels( anchor, out var behind );
			_anchor = pixels * ScaleFromScreen;
			var onScreen = !behind && new Rect( Vector2.Zero, viewport ).IsInside( _anchor );
			visible = Target.Active && (_component is null || _component.IsValid() && _component is not IPip { ShowPip: false })
				&& onScreen && anchor.DistanceSquared( camera.WorldPosition ) < MaxDistance * MaxDistance;
			PreviewOnly = pinToScreen && (!Nearby || !visible);
			visible |= pinToScreen;
			if ( pinToScreen && !onScreen )
			{
				// Keep the wire endpoint on the edge facing its object.
				var half = viewport * 0.5f;
				var direction = _anchor - half;
				if ( behind )
				{
					var delta = anchor - camera.WorldPosition;
					direction = new Vector2( Vector3.Dot( delta, camera.WorldRotation.Right ), -Vector3.Dot( delta, camera.WorldRotation.Up ) );
				}

				var extent = MathF.Max( MathF.Abs( direction.x ) / MathF.Max( half.x, 1f ), MathF.Abs( direction.y ) / MathF.Max( half.y, 1f ) );
				_anchor = half + (extent > 0.0001f ? direction / extent : new Vector2( 0, half.y ));
			}
		}

		SetClass( "behind", !visible );
		Center = _anchor + _offset;
		Push = Vector2.Zero;
		return visible;
	}

	internal void Move( Vector2 viewport, float step )
	{
		if ( _pickArea.IsValid() && _pickAreaScale != ScaleFromScreen )
		{
			_pickAreaScale = ScaleFromScreen;
			var diameter = PipOverlay.PickRadiusPixels * 2f * ScaleFromScreen;
			_pickArea.Style.Width = diameter;
			_pickArea.Style.Height = diameter;
		}

		// Track the world position immediately. Only the spacing adjustment needs easing.
		_offset += (Push - _offset * 0.08f).ClampLength( 40f ) * step;
		// Leave room at the screen edges for each callout to stay on its own side.
		var left = 0f;
		var right = 0f;
		var above = _caption.Box.Rect.Height * ScaleFromScreen;
		var below = 0f;
		foreach ( var option in _options )
		{
			var size = option.Box.Rect.Size * ScaleFromScreen;
			switch ( option.Side )
			{
				case PipCallout.Placement.Left: left = MathF.Max( left, size.x ); break;
				case PipCallout.Placement.Right: right = MathF.Max( right, size.x ); break;
				case PipCallout.Placement.Below:
					if ( below > 0 ) below += PipCallout.RowGap;
					below += size.y;
					break;
			}
		}

		var min = new Vector2( Radius + (left > 0 ? left + PipCallout.Gap : 0), Radius + above + PipCallout.Gap );
		var max = viewport - new Vector2( Radius + (right > 0 ? right + PipCallout.Gap : 0), Radius + (below > 0 ? below + PipCallout.Gap : 0) );
		Center = (_anchor + _offset).Clamp( min, Vector2.Max( min, max ) );
		_offset = Center - _anchor;
		var position = Center * ScaleToScreen - Box.Rect.Center;
		if ( _drawPosition == position ) return;

		_drawPosition = position;
		TranslatePixels( this, position );
	}

	internal void SetPipState( bool aimed, bool selected, bool wireTarget )
	{
		ShowCaption = aimed || selected || wireTarget;
		SetClass( "wire-target", wireTarget );
		SetClass( "aimed", aimed );
		SetClass( "active", selected );
	}

	internal static void TranslatePixels( Panel panel, Vector2 pixels )
	{
		// A matrix keeps fractional screen pixels. CSS lengths are rounded when scaled for layout.
		var transform = new PanelTransform();
		transform.AddMatrix3D( Matrix.CreateTranslation( new Vector3( pixels, 0 ) ) );
		panel.Style.Transform = transform;
	}

	internal void UpdateOptions( bool selected, PipWirePort inputSource, bool refresh, bool connectedInputsOnly = false )
	{
		if ( selected != _selected || inputSource != _inputSource || connectedInputsOnly != _connectedInputsOnly || refresh && (selected || inputSource is not null || _options.Count > 0) )
		{
			_selected = selected;
			_inputSource = inputSource;
			_connectedInputsOnly = connectedInputsOnly;
			RefreshOptions();
			foreach ( var option in _options )
			{
				if ( option is PipWirePort port ) port.RefreshWires();
			}
		}

		foreach ( var option in _options )
		{
			if ( option is PipToggleOption toggle ) toggle.UpdateValue();
		}
	}

	void RefreshOptions()
	{
		foreach ( var option in _options )
			option.Discovered = option is PipWirePort { ConnectedToSelection: true };

		if ( _selected || _inputSource is not null )
		{
			DiscoverGroups();
			DiscoverOptions( Target );
		}

		for ( int i = _options.Count - 1; i >= 0; i-- )
		{
			if ( _options[i].Discovered ) continue;
			_options[i].Delete( true );
			_options.RemoveAt( i );
		}

		// Connected inputs can be revealed first. Sort the visible rows independently of discovery order.
		_inputs.Clear();
		foreach ( var option in _options )
		{
			if ( option is PipWirePort { Port: SignalInputDescription } input ) _inputs.Add( input );
		}
		_inputs.Sort( CompareInputs );
	}

	static int CompareInputs( PipWirePort a, PipWirePort b )
	{
		var order = a.Port.Order.CompareTo( b.Port.Order );
		if ( order != 0 ) return order;
		order = b.Port.IsDefault.CompareTo( a.Port.IsDefault );
		if ( order != 0 ) return order;
		order = StringComparer.CurrentCultureIgnoreCase.Compare( a.Caption.Text, b.Caption.Text );
		if ( order != 0 ) return order;
		order = StringComparer.Ordinal.Compare( a.Port.Id, b.Port.Id );
		return order != 0 ? order : a.Component.Id.CompareTo( b.Component.Id );
	}

	void DiscoverOptions( GameObject obj )
	{
		foreach ( var component in obj.Components.GetAll() )
		{
			if ( _inputSource?.Port is SignalOutputDescription output )
			{
				foreach ( var input in SignalSystem.GetInputs( component ) )
				{
					if ( component.Active && SignalSystem.AreCompatible( output, input ) )
						AddPort( input );
				}
			}

			if ( !_selected || !component.Active ) continue;
			if ( _inputSource is null && !_connectedInputsOnly )
			{
				foreach ( var input in SignalSystem.GetInputs( component ) )
					AddPort( input );
			}

			foreach ( var port in SignalSystem.GetOutputs( component ) )
				AddPort( port );

			if ( obj != Target || TypeLibrary.GetType( component.GetType() ) is not { } type ) continue;
			foreach ( var property in type.Properties )
			{
				if ( !Pip.ToggleAttribute.Supports( property ) ) continue;

				var option = _options.Find( x => x is PipToggleOption toggle && toggle.Component == component && toggle.Property == property );
				if ( option is null )
				{
					option = new PipToggleOption( this, component, property );
					_options.Add( option );
				}

				option.Anchor = _groupChip;
				option.Caption.Text = LocalizedText.Resolve( property.Title ?? property.Name );
				option.Discovered = true;
			}
		}

		// Child components belong to this pip until another selectable object starts.
		foreach ( var child in obj.Children )
		{
			if ( !OwnsChild( child ) ) continue;
			if ( obj == Target && _groups.Count > 0 )
			{
				if ( child != _group ) continue;
				_groupChip = _options.Find( x => x is PipGroupOption g && g.Group == child ) as PipGroupOption;
				DiscoverOptions( child );
				_groupChip = null;
				continue;
			}

			DiscoverOptions( child );
		}
	}

	bool OwnsChild( GameObject child ) => (child.Active || _inputSource is not null) && child.NetworkMode != NetworkMode.Object && Parent is PipOverlay overlay && !overlay.HasPip( child );

	readonly List<GameObject> _groups = [];
	PipGroupOption _groupChip;

	/// <summary>
	/// With several children carrying ports (a bus full of seats), show a chip per child and only the picked one's ports.
	/// </summary>
	void DiscoverGroups()
	{
		_groups.Clear();

		// Dragging a wire on - every child's inputs can take it, there's no chip to pick one
		if ( !_selected ) return;

		var firsts = new List<Component>();
		foreach ( var child in Target.Children )
		{
			if ( !OwnsChild( child ) || FindPortComponent( child ) is not { } first ) continue;
			_groups.Add( child );
			firsts.Add( first );
		}

		if ( _groups.Count < 2 )
		{
			_groups.Clear();
			_group = null;
			return;
		}

		if ( !_groups.Contains( _group ) ) _group = null;

		var counts = new Dictionary<string, int>();
		for ( int i = 0; i < _groups.Count; i++ )
		{
			var child = _groups[i];
			var name = LocalizedText.Resolve( child.Name );
			var shared = _groups.Count( x => x.Name == child.Name ) > 1;
			counts[name] = counts.GetValueOrDefault( name ) + 1;

			var option = _options.Find( x => x is PipGroupOption g && g.Group == child ) as PipGroupOption;
			if ( option is null )
			{
				option = new PipGroupOption( this, firsts[i], child );
				_options.Add( option );
			}

			option.Caption.Text = shared ? $"{name} {counts[name]}" : name;
			option.SetClass( "on", child == _group );
			option.Discovered = true;
		}
	}

	Component FindPortComponent( GameObject obj )
	{
		foreach ( var component in obj.Components.GetAll() )
		{
			if ( component.Active && (SignalSystem.GetOutputs( component ).Any() || SignalSystem.GetInputs( component ).Any()) )
				return component;
		}

		foreach ( var child in obj.Children )
		{
			if ( OwnsChild( child ) && FindPortComponent( child ) is { } found )
				return found;
		}

		return null;
	}

	internal void SelectGroup( GameObject group )
	{
		_group = _group == group ? null : group;
		RefreshOptions();
		foreach ( var option in _options )
		{
			if ( option is PipWirePort port ) port.RefreshWires();
		}
	}

	internal PipWirePort RevealPort( Component component, string id, bool output )
	{
		IEnumerable<SignalPortDescription> ports = output ? SignalSystem.GetOutputs( component ) : SignalSystem.GetInputs( component );
		foreach ( var port in ports )
		{
			if ( string.Equals( port.Id, id, StringComparison.OrdinalIgnoreCase ) )
				return AddPort( port );
		}

		return null;
	}

	PipWirePort AddPort( SignalPortDescription port )
	{
		var option = _options.Find( x => x is PipWirePort wire && wire.Component == port.Component && wire.Port.Id == port.Id && wire.Port.Kind == port.Kind ) as PipWirePort;
		if ( option is null )
		{
			option = new PipWirePort( this, port );
			_options.Add( option );
		}

		option.Port = port;
		option.Anchor = _groupChip;
		option.Caption.Text = LocalizedText.Resolve( port.Title );
		option.Discovered = true;
		return option;
	}

	/// <summary>
	/// Rebuilds the controls on an open pip when their code changes in the editor.
	/// </summary>
	public override void OnHotloaded()
	{
		base.OnHotloaded();
		foreach ( var option in _options )
			option.Delete( true );
		_options.Clear();
		_inputs.Clear();
	}

	/// <summary>
	/// Keeps standalone component pips attached to their target.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( Parent is PipOverlay ) return;

		if ( !_component.IsValid() || _component is IPip { ShowPip: false } || this.Scene?.Camera is not { IsValid: true } camera || GetVisualCenter().DistanceSquared( camera.WorldPosition ) >= MaxDistance * MaxDistance )
		{
			Delete();
			return;
		}

		if ( Project( camera, camera.ScreenRect.Size * ScaleFromScreen ) )
		{
			Style.Left = Center.x;
			Style.Top = Center.y;
		}
		SetClass( "active", _inspector?.Selected.Contains( Target ) == true );
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		// Overlapping pick areas bubble to the overlay so the nearest pip wins.
		if ( Parent is PipOverlay ) return;

		e.StopPropagation();
		Inspect( _inspector ?? (SpawnMenuHost.GetActiveMode() as ContextMenuHost)?.Inspector, e.MouseButton );
	}

	internal void Inspect( Inspector inspector, MouseButtons button )
	{
		if ( !Target.IsValid() || !ToolMode.AllowsSelection( Target, Player.FindLocalPlayer()?.Network.Owner ) ) return;

		if ( button == MouseButtons.Right )
		{
			inspector?.OpenContextMenu( Target );
		}
		else if ( button == MouseButtons.Left )
		{
			inspector?.SelectObject( Target );
		}
	}
}
