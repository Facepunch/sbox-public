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
		public readonly DeformationSurface Surface;
		public readonly int Index;

		readonly MeshDeformer[] _prepared;
		readonly Vector3[] _source;
		readonly MeshComponent.MeshRenderFlags _flags;
		PolygonMesh _preview;
		PolygonMesh.DisplacementStroke _stroke;

		public Target( MeshComponent component, int? editIndex )
		{
			Component = component;
			Transform = component.WorldTransform;
			Original = component.Mesh;
			_flags = component.EditorRenderFlags;
			Surface = new( component );
			_source = Surface.Source ?? [];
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
				if ( !Surface.Apply( _prepared[i], Input, Layers[i].MeshToVolume ) ) return false;

			if ( Component.Deformation is not { } stack ) return true;
			if ( !Evaluate( _prepared.ElementAtOrDefault( Index ) ) ) return false;

			return Surface.Matches( stack.Enabled ? Result : _source );
		}

		public bool Evaluate( MeshDeformer layer, Transform? space = null )
		{
			Input.CopyTo( Result, 0 );
			if ( layer != null && !Surface.Apply( layer, Result, space ?? layer.MeshToVolume ) ) return false;
			for ( int i = Index + 1; i < Layers.Length; i++ )
				if ( !Surface.Apply( _prepared[i], Result, Layers[i].MeshToVolume ) ) return false;
			return true;
		}

		public void Begin()
		{
			_preview = Surface.GetPreview();
			_stroke = new( _preview );
			Component.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Wireframe;
		}

		public bool IsCurrent => Component.IsValid() && Component.Mesh == Original && Component.WorldTransform == Transform;

		public void Preview()
		{
			Surface.Write( Result, _stroke );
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
			Surface.Write( enabled && layers.Length > 0 ? Result : _source );
			if ( layers.Length == 0 ) Component.ClearDeformation();
			else Component.SetDeformation( layers, enabled, Surface );
			Component.RebuildMesh();
		}
	}
}
