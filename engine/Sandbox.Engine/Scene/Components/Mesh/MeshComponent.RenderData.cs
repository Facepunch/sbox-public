using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using HalfEdgeMesh;

namespace Sandbox;

public sealed partial class MeshComponent
{
	[Flags]
	public enum MeshRenderFlags
	{
		None = 0,
		Wireframe = 1,
		Vertices = 2,
		Subdivision = 4,

		/// <summary>Draw topology edits without replacing the model or its collision until the tool finishes.</summary>
		Preview = 8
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

	ToolRenderable _editorWireframe;
	ToolRenderable _editorEdges;
	ToolRenderable _editorVertices;
	PolygonMesh _editorMesh;
	Model _editorModel;
	int _editorTopologyVersion;
	VertexHandle[] _editorVertexHandles = [];
	readonly List<Vector3> _editorPositions = [];
	readonly List<Vector3> _editorVisiblePositions = [];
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
		_editorVertexHandles = [];
		_editorPositions.Clear();
		_editorVisiblePositions.Clear();
		_editorEdgeIndices.Clear();
		EditorRenderDataChanged?.Invoke();
	}

	void UpdateEditorRenderData( bool positionsChanged = false )
	{
		if ( Scene?.IsEditor != true || !Active || Mesh is null || Model is null )
			return;

		var topologyChanged = _editorMesh != Mesh || _editorTopologyVersion != Mesh.TopologyVersion;
		var geometryChanged = positionsChanged || topologyChanged || _editorModel != Model;
		if ( topologyChanged )
		{
			_editorVertexHandles = Mesh.VertexHandles.ToArray();
			var vertexIndices = new int[Mesh.Topology.VertexCount];
			for ( var i = 0; i < _editorVertexHandles.Length; ++i )
				vertexIndices[_editorVertexHandles[i].Index] = i;
			_editorEdgeIndices.Clear();
			foreach ( var edge in Mesh.GetVisibleEdgeHandles() )
			{
				Mesh.GetEdgeVertices( edge, out var a, out var b );
				_editorEdgeIndices.Add( vertexIndices[a.Index] );
				_editorEdgeIndices.Add( vertexIndices[b.Index] );
			}
		}

		if ( geometryChanged )
		{
			CollectionsMarshal.SetCount( _editorPositions, _editorVertexHandles.Length );
			var positions = CollectionsMarshal.AsSpan( _editorPositions );
			for ( var i = 0; i < positions.Length; ++i )
				positions[i] = Mesh.GetVertexPosition( _editorVertexHandles[i] );

			_editorWireframe?.MarkDirty();
			_editorEdges?.MarkDirty();
			_editorVertices?.MarkDirty();
			_editorMesh = Mesh;
			_editorModel = Model;
			_editorTopologyVersion = Mesh.TopologyVersion;
		}

		_editorWireframe ??= new ToolRenderable( RenderEditorWireframe );
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Wireframe ) )
			_editorEdges ??= new ToolRenderable( RenderEditorEdges );
		else
		{
			_editorEdges?.Dispose();
			_editorEdges = null;
		}
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Vertices ) )
		{
			if ( Mesh.HasHiddenFaces && (geometryChanged || _editorVertices is null) )
			{
				_editorVisiblePositions.Clear();
				for ( var i = 0; i < _editorPositions.Count; ++i )
				{
					if ( !Mesh.IsVertexHidden( _editorVertexHandles[i] ) )
						_editorVisiblePositions.Add( _editorPositions[i] );
				}
			}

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
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorEdges( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_overlay";
		context.Color = new Color( 0.3137f, 0.7843f, 1, 1 );
		context.IgnoreDepth = false;
		context.RenderOrder = 1;
		context.LineThickness = 2;
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Subdivision ) )
		{
			context.LineThickness = 1;
			context.Color = context.Color.WithAlpha( 0.55f );
			Mesh.DrawSubdivisionGrid( context );
		}
		context.Color = context.Color.Darken( 0.3f ).WithAlpha( 0.2f );
		context.IgnoreDepth = true;
		context.RenderOrder = 2;
		context.LineThickness = 1;
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorVertices( ToolRenderContext context )
	{
		var positions = CollectionsMarshal.AsSpan( _editorMesh.HasHiddenFaces ? _editorVisiblePositions : _editorPositions );
		context.Component = this;
		context.Tag = "editor_overlay";
		context.Color = new Color( 1, 1, 0.3f, 1 );
		context.IgnoreDepth = false;
		context.RenderOrder = 3;
		context.DrawPoints( positions );
		context.Color = context.Color.Darken( 0.3f ).WithAlpha( 0.4f );
		context.IgnoreDepth = true;
		context.RenderOrder = 4;
		context.DrawPoints( positions );
	}
}
