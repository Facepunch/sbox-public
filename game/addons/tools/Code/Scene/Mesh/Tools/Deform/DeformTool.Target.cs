using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class DeformTool
{
	/// <summary>Keep the original mesh out of the preview. Evaluate the unchanged prefix only once.</summary>
	sealed class Target
	{
		public readonly MeshComponent Component;
		public readonly Transform Transform;
		public readonly PolygonMesh Original;
		public readonly MeshDeformer[] Layers;
		public readonly Vector3[] Input;
		public readonly Vector3[] Result;
		public readonly int Index;

		readonly MeshDeformer[] _prepared;
		readonly Vector3[] _source;
		readonly MeshComponent.MeshRenderFlags _flags;
		PolygonMesh _preview;
		VertexHandle[] _previewHandles;
		PolygonMesh.DisplacementStroke _stroke;

		public Target( MeshComponent component, int? editIndex )
		{
			Component = component;
			Transform = component.WorldTransform;
			Original = component.Mesh;
			_flags = component.EditorRenderFlags;
			_source = component.ReadDeformationSource() ?? [];
			Layers = component.Deformation?.Layers ?? [];
			_prepared = new MeshDeformer[Layers.Length];
			Index = editIndex ?? Layers.Length;
			Input = Index == 0 ? _source : (Vector3[])_source.Clone();
			Result = new Vector3[_source.Length];
		}

		// Never overwrite independent vertex edits with an out-of-date rest pose.
		public bool Prepare()
		{
			if ( Result.Length == 0 || Index > Layers.Length ) return false;
			if ( Component.Deformation is { Layers: null } ) return false;
			if ( !Transform.IsValid || Transform.Scale.x == 0 || Transform.Scale.y == 0 || Transform.Scale.z == 0 ) return false;

			for ( int i = 0; i < Layers.Length; i++ )
			{
				var layer = Layers[i];
				if ( layer is null || !layer.MeshToVolume.IsValid || !layer.Size.IsFinite ) return false;
				if ( layer.Size.x <= 0 || layer.Size.y <= 0 || layer.Size.z <= 0 ) return false;
				_prepared[i] = layer.Prepare();
				if ( _prepared[i] == null ) return false;
			}

			for ( int i = 0; i < Index; i++ )
				if ( !_prepared[i].Apply( Input, Layers[i].MeshToVolume ) ) return false;

			if ( Component.Deformation is not { } stack ) return true;
			if ( !Evaluate( _prepared.ElementAtOrDefault( Index ) ) ) return false;

			var expected = stack.Enabled ? Result : _source;
			int index = 0;
			foreach ( var vertex in Original.VertexHandles )
			{
				if ( !Original.GetVertexPosition( vertex ).AlmostEqual( expected[index], 0.001f ) ) return false;
				index++;
			}

			return true;
		}

		public bool Evaluate( MeshDeformer layer, Transform? space = null )
		{
			Input.CopyTo( Result, 0 );
			if ( layer != null && !layer.Apply( Result, space ?? layer.MeshToVolume ) ) return false;
			for ( int i = Index + 1; i < Layers.Length; i++ )
				if ( !_prepared[i].Apply( Result, Layers[i].MeshToVolume ) ) return false;
			return true;
		}

		public void Begin()
		{
			_preview = new PolygonMesh { Transform = Original.Transform };
			_preview.MergeMesh( Original, Transform.Zero, out var map, out _, out _ );
			_previewHandles = new VertexHandle[Result.Length];
			int index = 0;
			foreach ( var vertex in Original.VertexHandles )
				_previewHandles[index++] = map[vertex];

			_stroke = new( _preview );
			Component.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Wireframe;
		}

		public bool IsCurrent => Component.IsValid() && Component.Mesh == Original && Component.WorldTransform == Transform;

		public void Preview()
		{
			for ( int i = 0; i < Result.Length; i++ )
				_stroke.SetVertexPosition( _previewHandles[i], Result[i] );
			Component.PreviewMesh( _preview );
		}

		public void Restore()
		{
			if ( Component.IsValid() )
			{
				if ( Component.Mesh == Original ) Component.PreviewMesh( null );
				Component.EditorRenderFlags = _flags;
			}
			_stroke.Dispose();
		}

		public void Write( MeshDeformer[] layers, bool enabled )
		{
			var positions = enabled ? Result : _source;
			int index = 0;
			foreach ( var vertex in Original.VertexHandles )
				Original.SetVertexPosition( vertex, positions[index++] );

			if ( layers.Length == 0 ) Component.ClearDeformation();
			else Component.SetDeformation( layers, enabled, _source );
			Component.RebuildMesh();
		}
	}
}
