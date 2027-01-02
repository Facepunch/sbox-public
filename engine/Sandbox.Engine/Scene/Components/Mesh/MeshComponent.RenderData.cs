using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Sandbox;

public sealed partial class MeshComponent
{
	/// <summary>Display temporary geometry without replacing the serialized mesh, its collision or its pick surface.</summary>
	internal void SetEditorPreview( PolygonMesh mesh )
	{
		if ( !Scene.IsEditor || !CanPreview ) return;

		if ( mesh is null )
		{
			DeletePreview();
			UpdateRenderFlags();
		}
		else if ( mesh.IsDirty || !_previewActive || _editorMesh != mesh )
		{
			mesh.SetSmoothingAngle( SmoothingAngle );
			mesh.BuildRenderMeshes();
			ShowPreview( mesh );
		}
		else
		{
			mesh.UpdateVertexData( Model, _preview );
		}

		UpdateEditorRenderData( positionsChanged: true, mesh: mesh );
	}

	[Flags]
	public enum MeshRenderFlags
	{
		None = 0,
		Wireframe = 1,
		Vertices = 2,
		Subdivision = 4,

		/// <summary>Draw topology edits without replacing the model or its collision until the tool finishes.</summary>
		Preview = 8,

		/// <summary>Tint the visible faces of a selected mesh in the editor.</summary>
		Selection = 16
	}

	[Hide, JsonIgnore]
	public MeshRenderFlags EditorRenderFlags
	{
		get;
		set
		{
			if ( field == value )
				return;

			var finishPreview = field.HasFlag( MeshRenderFlags.Preview ) && !value.HasFlag( MeshRenderFlags.Preview );
			field = value;
			if ( finishPreview ) RebuildRenderMesh();
			_editorEdges?.MarkDirty();
			UpdateEditorRenderData();
		}
	}

	public event Action EditorRenderDataChanged;

	internal readonly record struct OverlayStyle( Color SelectionFill, Color Edges, Color Vertices,
		int EdgeWidth, int VertexSize, float HiddenEdgeOpacity, float HiddenVertexOpacity )
	{
		internal static readonly OverlayStyle Default = new(
			Color.Yellow.WithAlpha( 0.3f ), new( 0.3137f, 0.7843f, 1 ), new( 0.3137f, 0.7843f, 1 ),
			2, 8, 0.2f, 0.4f );
	}

	internal static OverlayStyle Overlays { get; set; } = OverlayStyle.Default;

	internal void RefreshEditorOverlays()
	{
		if ( _editorEdges is null && _editorVertices is null ) return;

		_editorEdges?.MarkDirty();
		_editorVertices?.MarkDirty();
		UpdateEditorRenderState();
	}

	ToolRenderable _editorWireframe;
	ToolRenderable _editorEdges;
	ToolRenderable _editorVertices;
	PolygonMesh _editorMesh;
	Model _editorModel;
	int _editorTopologyVersion;
	readonly List<int> _editorEdgeIndices = [];
	Color _editorWireframeColor;
	bool _editorHidden;

	void DeleteEditorRenderData()
	{
		_editorWireframe?.Dispose();
		_editorEdges?.Dispose();
		_editorVertices?.Dispose();
		_editorWireframe = null;
		_editorEdges = null;
		_editorVertices = null;
		_editorMesh = null;
		_editorModel = null;
		_editorEdgeIndices.Clear();
		EditorRenderDataChanged?.Invoke();
	}

	void UpdateEditorRenderData( bool positionsChanged = false, PolygonMesh mesh = null )
	{
		mesh ??= Mesh;
		if ( Scene?.IsEditor != true || !Active || mesh is null || Model is null )
			return;

		var topologyChanged = _editorMesh != mesh || _editorTopologyVersion != mesh.TopologyVersion;
		var geometryChanged = positionsChanged || topologyChanged || _editorModel != Model;
		if ( topologyChanged )
		{
			_editorEdgeIndices.Clear();
			_editorEdgeIndices.EnsureCapacity( mesh.Topology.HalfEdgeCount );
			foreach ( var edge in mesh.GetVisibleEdgeHandles() )
			{
				mesh.GetEdgeVertices( edge, out var a, out var b );
				_editorEdgeIndices.Add( a.Index );
				_editorEdgeIndices.Add( b.Index );
			}
		}

		if ( geometryChanged )
		{
			_editorWireframe?.MarkDirty();
			_editorEdges?.MarkDirty();
			_editorVertices?.MarkDirty();
			_editorMesh = mesh;
			_editorModel = Model;
			_editorTopologyVersion = mesh.TopologyVersion;
		}

		_editorWireframe ??= new ToolRenderable( RenderEditorWireframe );
		if ( (EditorRenderFlags & (MeshRenderFlags.Wireframe | MeshRenderFlags.Selection)) != 0 )
			_editorEdges ??= new ToolRenderable( RenderEditorEdges );
		else
		{
			_editorEdges?.Dispose();
			_editorEdges = null;
		}
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Vertices ) )
		{
			_editorVertices ??= new ToolRenderable( RenderEditorVertices );
		}
		else
		{
			_editorVertices?.Dispose();
			_editorVertices = null;
		}

		UpdateEditorRenderState();
		if ( geometryChanged )
			EditorRenderDataChanged?.Invoke();
	}

	void UpdateEditorRenderState()
	{
		var color = GameObject.IsPrefabInstance ? (Color)"#6FB7C9" : Color.White;
		if ( _editorWireframeColor != color )
		{
			_editorWireframeColor = color;
			_editorWireframe?.MarkDirty();
		}
		var hidden = GameObject.Tags.Has( "hidden" );
		var visibilityChanged = _editorHidden != hidden;
		_editorHidden = hidden;
		Update( _editorWireframe );
		Update( _editorEdges );
		Update( _editorVertices );
		if ( visibilityChanged )
			EditorRenderDataChanged?.Invoke();

		void Update( ToolRenderable renderable )
		{
			if ( renderable is null )
				return;
			renderable.Transform = WorldTransform;
			renderable.Enabled = !hidden;
			renderable.Update( Scene.DebugSceneWorld );
		}
	}

	void RenderEditorWireframe( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_wireframe";
		context.Color = _editorWireframeColor;
		context.DrawIndexedLines( _editorMesh.VertexPositions, CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorEdges( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_overlay";
		context.IgnoreDepth = false;
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Selection ) )
		{
			context.Color = Overlays.SelectionFill;
			_editorMesh.DrawSelection( context );
		}

		if ( !EditorRenderFlags.HasFlag( MeshRenderFlags.Wireframe ) ) return;
		context.Color = Overlays.Edges;
		context.RenderOrder = 1;
		context.LineThickness = Overlays.EdgeWidth;
		context.DrawIndexedLines( _editorMesh.VertexPositions, CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Subdivision ) )
		{
			context.LineThickness = 1;
			context.Color = context.Color.WithAlpha( 0.55f );
			_editorMesh.DrawSubdivisionGrid( context );
		}
		if ( Overlays.HiddenEdgeOpacity <= 0 ) return;
		context.Color = Overlays.Edges.Darken( 0.3f ).WithAlpha( Overlays.HiddenEdgeOpacity );
		context.IgnoreDepth = true;
		context.RenderOrder = 2;
		context.LineThickness = 1;
		context.DrawIndexedLines( _editorMesh.VertexPositions, CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorVertices( ToolRenderContext context )
	{
		// Edges index the topology directly. Only points need a compacted view of sparse or hidden vertices.
		var positions = _editorMesh.VertexPositions;
		bool filter = _editorMesh.HasHiddenFaces || !_editorMesh.Topology.VerticesPacked;
		using var visible = filter ? new PooledSpan<Vector3>( positions.Length ) : default;
		if ( filter )
		{
			int count = 0;
			foreach ( var vertex in _editorMesh.VertexHandles )
			{
				if ( !_editorMesh.IsVertexHidden( vertex ) )
					visible.Span[count++] = positions[vertex.Index];
			}
			positions = visible.Span[..count];
		}

		context.Component = this;
		context.Tag = "editor_overlay";
		context.Color = Overlays.Vertices;
		context.IgnoreDepth = false;
		context.RenderOrder = 3;
		context.DrawPoints( positions, Overlays.VertexSize );
		if ( Overlays.HiddenVertexOpacity <= 0 ) return;
		context.Color = Overlays.Vertices.Darken( 0.3f ).WithAlpha( Overlays.HiddenVertexOpacity );
		context.IgnoreDepth = true;
		context.RenderOrder = 4;
		context.DrawPoints( positions, Overlays.VertexSize );
	}
}
