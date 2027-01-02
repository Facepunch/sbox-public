using HalfEdgeMesh;

namespace Editor.MeshEditor;

public record struct BevelParameters
{
	[Hide]
	private float _width;

	[Title( "Steps" ), Range( 0, 32 ), WideMode]
	public int Steps { get; set; } = 1;

	[Title( "Shape" ), Range( 0.0f, 1.0f ), WideMode]
	public float Shape { get; set; } = 1.0f;

	[WideMode]
	public PolygonMesh.BevelWidthType WidthType { get; set; }

	[Title( "Width" ), Editor( "mesh.distance" ), Range( 0.0625f, 256.0f, clamped: false ), WideMode, DefaultValue( 8.0f )]
	public float Width
	{
		readonly get => Math.Max( _width, 0.0625f );
		set => _width = Math.Max( value, 0.0625f );
	}

	[Title( "Soft Edges" ), WideMode]
	public bool SoftEdges { get; set; } = false;

	[Hide]
	public readonly int SegmentCount => Math.Max( 1, Steps * 2 );

	public BevelParameters() : this( 1, 1.0f, 8.0f, false )
	{
	}

	public BevelParameters( int steps, float shape, float width, bool softEdges )
	{
		Steps = steps;
		Shape = shape;
		_width = default;
		SoftEdges = softEdges;
		Width = width;
	}
}

[Alias( "tools.bevel-tool" )]
public partial class BevelTool : EditorTool
{
	sealed record Target( MeshComponent Component, PolygonMesh Mesh, int[] Indices )
	{
		public MeshComponent.MeshRenderFlags RenderFlags { get; set; }

		public bool HasCorners()
		{
			foreach ( var index in Indices )
			{
				var first = Mesh.VertexHandleFromIndex( index ).Edge;
				if ( !first.IsValid ) continue;
				var next = first.OppositeEdge.NextEdge;
				if ( next != first && next.OppositeEdge.NextEdge == first ) return true;
			}

			return false;
		}
	}

	readonly Target[] _targets;
	readonly bool _vertices;

	public BevelTool( IEnumerable<IGrouping<MeshComponent, MeshEdge>> edges )
	{
		_targets = edges.Select( group => new Target( group.Key, group.Key.Mesh, group.Select( e => e.HandleIndex ).ToArray() ) ).ToArray();
	}

	public BevelTool( IEnumerable<IGrouping<MeshComponent, MeshVertex>> vertices )
	{
		_vertices = true;
		Parameters = EditorCookie.Get( VertexParametersCookie, new BevelParameters { Width = Parameters.Width, Steps = 0 } );
		_targets = vertices.Select( group => new Target( group.Key, group.Key.Mesh, group.Select( v => v.HandleIndex ).ToArray() ) ).ToArray();
	}

	[Editor( "mesh.distance" ), Range( 0.0625f, 256.0f, clamped: false ), WideMode, DefaultValue( 8.0f )]
	public float Width
	{
		get => Parameters.Width;
		set => Parameters = Parameters with { Width = value };
	}

	[Range( 0, 32 ), WideMode]
	public int Steps
	{
		get => Parameters.Steps;
		set => Parameters = Parameters with { Steps = value };
	}

	[Range( 0.0f, 1.0f ), WideMode]
	public float Shape
	{
		get => Parameters.Shape;
		set => Parameters = Parameters with { Shape = value };
	}

	const string VertexParametersCookie = "MeshEditor.Bevel.VertexParameters";
	private const string ParametersCookie = "MeshEditor.Bevel.Parameters";
	private static readonly BevelParameters DefaultParameters = new();

	private readonly List<IMeshElement> _results = [];
	private readonly ToolUndoStack _undo = new();
	private BevelParameters _parametersBeforeEdit;
	private bool _applied;
	private BevelParameters? _previewParameters;

	[InlineEditor( Label = false )]
	public BevelParameters Parameters { get; set; } = EditorCookie.Get( ParametersCookie, DefaultParameters );

	public override void OnEnabled()
	{
		_undo.Push( "Activate Bevel Tool", CancelFromUndo );
		foreach ( var target in _targets )
		{
			var component = target.Component;
			if ( !component.IsValid() ) continue;
			target.RenderFlags = component.EditorRenderFlags;
			component.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Wireframe | MeshComponent.MeshRenderFlags.Preview;
		}
	}

	public override void OnDisabled()
	{
		if ( !_applied )
			RestoreOriginals();

		foreach ( var target in _targets )
		{
			if ( target.Component.IsValid() )
				target.Component.EditorRenderFlags = target.RenderFlags;
		}

		_previewParameters = null;
		_undo.Clear();
		_results.Clear();
	}

	public override void OnUpdate() => UpdateBevel();

	public void UpdateBevel()
	{
		var parameters = Parameters;
		if ( _previewParameters == parameters ) return;
		_previewParameters = parameters;
		_results.Clear();

		foreach ( var target in _targets )
		{
			var component = target.Component;
			if ( !component.IsValid() ) continue;

			try
			{
				var mesh = new PolygonMesh { Transform = target.Mesh.Transform };
				mesh.MergeMesh( target.Mesh, Transform.Zero, out var vertices, out var edges, out _ );

				if ( _vertices )
				{
					var corners = target.Indices.Select( i => vertices[target.Mesh.VertexHandleFromIndex( i )] ).ToArray();
					if ( !mesh.BevelVertices( corners, parameters.Width, parameters.SegmentCount, parameters.Shape, out var created ) )
					{
						component.Mesh = target.Mesh;
						continue;
					}

					component.Mesh = mesh;
					foreach ( var vertex in created )
						_results.Add( new MeshVertex( component, vertex ) );
					continue;
				}

				var bevelEdges = target.Indices.Select( i => edges[target.Mesh.HalfEdgeHandleFromIndex( i )] ).ToList();

				var newOuterEdges = new List<HalfEdgeHandle>();
				var newInnerEdges = new List<HalfEdgeHandle>();
				var facesNeedingUVs = new List<FaceHandle>();
				var newFaces = new List<FaceHandle>();

				if ( !mesh.BevelEdges(
					bevelEdges,
					PolygonMesh.BevelEdgesMode.RemoveClosedEdges,
					parameters.SegmentCount,
					parameters.Width,
					parameters.Shape,
					parameters.WidthType,
					newOuterEdges,
					newInnerEdges,
					newFaces,
					facesNeedingUVs ) )
				{
					component.Mesh = target.Mesh;
					continue;
				}

				var smoothMode = parameters.SoftEdges
					? PolygonMesh.EdgeSmoothMode.Soft
					: PolygonMesh.EdgeSmoothMode.Default;

				foreach ( var edge in newInnerEdges )
					mesh.SetEdgeSmoothing( edge, smoothMode );

				foreach ( var face in facesNeedingUVs )
					mesh.TextureAlignToGrid( mesh.Transform, face );

				mesh.ComputeFaceTextureParametersFromCoordinates( newFaces );

				component.Mesh = mesh;
				newOuterEdges.AddRange( newInnerEdges );
				foreach ( var edge in newOuterEdges )
					_results.Add( new MeshEdge( component, edge ) );
			}
			catch ( Exception e )
			{
				// Bad topology can make beveling throw, show the original mesh so the tool stays usable
				component.Mesh = target.Mesh;
				Log.Warning( e, $"Bevel failed: {e.Message}" );
			}
		}
	}

	public void BeginParameterEdit()
	{
		_parametersBeforeEdit = Parameters;
	}

	public void CommitParameterEdit( string title )
	{
		if ( _parametersBeforeEdit == Parameters )
			return;

		var before = _parametersBeforeEdit;
		var after = Parameters;
		SetParameters( after );

		_undo.Push( title,
			undo: () => SetParameters( before ),
			redo: () => SetParameters( after ) );
	}

	public void Apply()
	{
		UpdateBevel();
		var components = _targets
			.Select( x => x.Component )
			.Where( x => x.IsValid() )
			.ToArray();

		if ( components.Length == 0 )
		{
			GoBack();
			return;
		}

		var resultMeshes = components.ToDictionary( x => x, x => x.Mesh );
		RestoreOriginals();
		_undo.Clear();

		using var scope = SceneEditorSession.Scope();

		using ( SceneEditorSession.Active.UndoScope( _vertices ? "Bevel Vertices" : "Bevel Edges" )
			.WithComponentChanges( components )
			.Push() )
		{
			var selection = SceneEditorSession.Active.Selection;
			selection.Clear();

			foreach ( var component in components )
				component.Mesh = resultMeshes[component];

			foreach ( var element in _results )
				selection.Add( element );
		}

		_applied = true;
		GoBack();
	}

	public void Cancel()
	{
		using var scope = SceneEditorSession.Scope();

		_undo.Clear();
		RestoreOriginals();
		GoBack();
	}

	private void CancelFromUndo()
	{
		using var scope = SceneEditorSession.Scope();

		RestoreOriginals();
		GoBack();
	}

	private void SetParameters( BevelParameters parameters )
	{
		Parameters = parameters;
		EditorCookie.Set( _vertices ? VertexParametersCookie : ParametersCookie, parameters );
		UpdateBevel();
	}

	private void RestoreOriginals()
	{
		foreach ( var target in _targets )
		{
			if ( target.Component.IsValid() )
				target.Component.Mesh = target.Mesh;
		}
	}

	private void GoBack()
	{
		EditorToolManager.SetSubTool( _vertices ? nameof( VertexTool ) : nameof( EdgeTool ) );
	}
}
