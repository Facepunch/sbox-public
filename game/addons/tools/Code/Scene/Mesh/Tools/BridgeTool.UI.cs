namespace Editor.MeshEditor;

partial class BridgeTool
{
	public static bool Merge { get; set; }
	public static float MergeFactor { get; set; } = 0.5f;
	static PolygonMesh.BridgeInterpolationMode _chainInterpolation = PolygonMesh.BridgeInterpolationMode.BlendSurface;
	static PolygonMesh.BridgeInterpolationMode _loopInterpolation = PolygonMesh.BridgeInterpolationMode.BlendPath;
	public static float Smoothness { get; set; } = 1;
	public static float ProfileFactor { get; set; }
	public static PolygonMesh.BridgeProfileShape ProfileShape { get; set; }
	public static int NumSteps { get; set; } = 4;
	public static int Twist { get; set; } = 0;
	public static PolygonMesh.BridgeUVMode UVMode { get; set; } = PolygonMesh.BridgeUVMode.Auto;
	public static float RepeatsU { get; set; } = 1.0f;
	public static float RepeatsV { get; set; } = 1.0f;

	PolygonMesh.BridgeInterpolationMode Interpolation
	{
		get => _closed ? _loopInterpolation : _chainInterpolation;
		set
		{
			if ( _closed ) _loopInterpolation = value;
			else _chainInterpolation = value;
		}
	}

	public override Widget CreateToolSidebar()
	{
		return new BridgeToolWidget( this );
	}

	public class BridgeToolWidget : ToolSidebarWidget
	{
		private readonly BridgeTool _tool;

		private struct BridgeProperties( BridgeTool tool )
		{
			[Hide] public bool CanTwist => tool._closed;
			[Hide] public bool HasCuts => !Merge && NumSteps > 1;
			[Hide] public bool IsCurved => HasCuts && Mode != PolygonMesh.BridgeInterpolationMode.Linear;
			[Hide] public bool HasRepeats => !Merge && UVMode != PolygonMesh.BridgeUVMode.Auto;

			/// <summary>Weld the two boundaries into a single seam without creating faces.</summary>
			[Title( "Merge" )]
			public readonly bool Weld { get => Merge; set => Merge = value; }

			/// <summary>Place the seam on the first boundary at 0, the second at 1, or halfway between them at 0.5.</summary>
			[Title( "Merge Factor" ), Range( 0, 1 ), Step( 0.01f ), WideMode, ShowIf( nameof( Weld ), true )]
			public readonly float Fraction { get => MergeFactor; set => MergeFactor = value; }

			/// <summary>Divide the bridge into this many segments. Use more than one to shape the span.</summary>
			[Title( "Steps" ), Range( 1, 128 ), Step( 1 ), WideMode, HideIf( nameof( Weld ), true )]
			public readonly int Steps { get => NumSteps; set => NumSteps = value; }

			/// <summary>Offset the matching vertices around the second loop by this many edges.</summary>
			[Title( "Twist" ), Range( -100, 100, true, false ), Step( 1 ), ShowIf( nameof( CanTwist ), true )]
			public readonly int TwistAmount { get => Twist; set => Twist = value; }

			/// <summary>Connect vertices directly, follow the path handles, or follow the neighboring surfaces.</summary>
			[Title( "Interpolation" ), WideMode, ShowIf( nameof( HasCuts ), true )]
			public readonly PolygonMesh.BridgeInterpolationMode Mode { get => tool.Interpolation; set => tool.Interpolation = value; }

			/// <summary>Blend from a straight connection at 0 to the full curve at 1.</summary>
			[Title( "Smoothness" ), Range( 0, 1 ), Step( 0.01f ), WideMode, ShowIf( nameof( IsCurved ), true )]
			public readonly float Blend { get => Smoothness; set => Smoothness = value; }

			/// <summary>Narrow the middle with a negative value or widen it with a positive value.</summary>
			[Title( "Profile Factor" ), Range( -0.99f, 1 ), Step( 0.01f ), WideMode, ShowIf( nameof( HasCuts ), true )]
			public readonly float Factor { get => ProfileFactor; set => ProfileFactor = value; }

			/// <summary>Choose how the width changes between the ends and the middle.</summary>
			[Title( "Profile Shape" ), ShowIf( nameof( HasCuts ), true )]
			public readonly PolygonMesh.BridgeProfileShape Shape { get => ProfileShape; set => ProfileShape = value; }

			/// <summary>Choose which texture axis runs along the bridge, or let Hammer choose automatically.</summary>
			[Title( "UV Mode" ), WideMode, HideIf( nameof( Weld ), true )]
			public readonly PolygonMesh.BridgeUVMode UVs { get => UVMode; set => UVMode = value; }

			[Title( "Repeats U" ), Range( 0.01f, 100.0f, true, false ), Step( 0.0625f ), ShowIf( nameof( HasRepeats ), true )]
			public readonly float U { get => RepeatsU; set => RepeatsU = value; }

			[Title( "Repeats V" ), Range( 0.01f, 100.0f, true, false ), Step( 0.0625f ), ShowIf( nameof( HasRepeats ), true )]
			public readonly float V { get => RepeatsV; set => RepeatsV = value; }
		}

		[InlineEditor( Label = false )]
		readonly BridgeProperties _bridgeProperties;

		public BridgeToolWidget( BridgeTool tool ) : base()
		{
			_tool = tool;
			_bridgeProperties = new( tool );

			AddTitle( "Bridge Tool", "device_hub" );

			var group = AddGroup( "Properties" );

			var sheet = new ControlSheet();
			var control = sheet.AddRow( this.GetSerialized().GetProperty( nameof( _bridgeProperties ) ) );
			control.OnChildValuesChanged += _ => _tool.UpdateBridge();
			group.Add( sheet );

			Layout.AddStretchCell();
			_tool.UpdateBridge();
		}

		[Shortcut( "mesh.bridge-increase", "CTRL+]", typeof( SceneViewWidget ) )]
		private void IncreaseSteps()
		{
			if ( Merge ) return;
			NumSteps = Math.Min( 128, NumSteps + 1 );
			_tool.UpdateBridge();
		}

		[Shortcut( "mesh.bridge-decrease", "CTRL+[", typeof( SceneViewWidget ) )]
		private void DecreaseSteps()
		{
			if ( Merge ) return;
			NumSteps = Math.Max( 1, NumSteps - 1 );
			_tool.UpdateBridge();
		}
	}

	public override Widget CreateToolFooter() => new Actions( this );

	sealed class Actions : ToolSidebarWidget
	{
		readonly BridgeTool _tool;

		public Actions( BridgeTool tool )
		{
			_tool = tool;
			VerticalSizeMode = SizeMode.CanShrink;

			var row = Layout.AddRow();
			row.Spacing = 6;
			row.Add( new Button( "Cancel", "close" ) { Clicked = Cancel, ToolTip = ShortcutTip( "Discard preview", "mesh.bridge-cancel" ) } );
			var apply = row.Add( new Button.Primary( "Apply", "done" ) { Clicked = Apply, ToolTip = ShortcutTip( "Apply bridge", "mesh.bridge-apply" ) } );
			apply.Bind( "Enabled" ).ReadOnly().From( () => _tool._createdEdges is not null, null );
		}

		[Shortcut( "mesh.bridge-apply", "Enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.bridge-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();
	}
}
