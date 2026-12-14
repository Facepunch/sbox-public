using Borealis.Source2.Models;
using Borealis.Source2.World;
using static Sandbox.ModelRenderer;
using ProbeVolume = Borealis.LightProbeVolume;

namespace Sandbox.Mounting.Source2;

sealed partial class WorldScene
{
	static GameObject CreateObject( GameObject parent, string name )
	{
		var go = new GameObject( true, System.IO.Path.GetFileNameWithoutExtension( name ) ) { Parent = parent, IsStatic = true };
		go.Tags.Add( "world" );
		return go;
	}

	static bool IsHiddenBlocker( ObjectTypeFlags flags ) =>
		flags.HasFlag( ObjectTypeFlags.BlockLight | ObjectTypeFlags.NoShadows );

	static ShadowRenderType Shadows( ObjectTypeFlags flags ) =>
		(flags & ObjectTypeFlags.BlockLight) != 0 ? ShadowRenderType.ShadowsOnly :
		(flags & ObjectTypeFlags.NoShadows) != 0 ? ShadowRenderType.Off : ShadowRenderType.On;

	void AddObject( GameObject parent, WorldSceneObject source, List<ProbeVolume> probes )
	{
		if ( IsHiddenBlocker( source.Flags ) ) return;
		var isModel = (source.Flags & ObjectTypeFlags.Model) != 0;
		var transform = MapGeometry.ToTransform( source.Transform, Vector3.Zero );
		var tint = isModel ? new Color( source.Tint.X, source.Tint.Y, source.Tint.Z, source.Tint.W ) : Color.White;

		// Compiler-generated world meshes can carry both lightmapped and probe-lit
		// draws. Read them once here and leave standalone props to the model loader.
		if ( parent.Scene.Lightmap?.Textures is not null && (!isModel || source.Model.Contains( "/worldnodes/", StringComparison.Ordinal ))
			&& local.Contains( source.Model + "_c" ) && local.ReadDependency( source.Model ) is { } bytes )
		{
			var file = ModelFile.Read( bytes, local.ReadDependency );
			var groups = isModel ? source.MeshGroups( file.DefaultMeshGroupMask ) : file.DefaultMeshGroupMask;
			int skin = 0;
			if ( isModel && !string.IsNullOrEmpty( source.Skin ) )
			{
				for ( int i = 1; i < file.MaterialGroups.Count; i++ )
					if ( string.Equals( file.MaterialGroups[i].Name, source.Skin, StringComparison.OrdinalIgnoreCase ) ) skin = i;
			}

			var fragments = new List<Fragment>();
			foreach ( var mesh in file.Meshes )
			{
				if ( (mesh.LodMask & 1) == 0 || (mesh.MeshGroupMask & groups) == 0 ) continue;
				foreach ( var draw in mesh.DrawCalls )
				{
					var call = skin > 0 ? draw with { Material = file.MaterialFor( draw.Material, skin ) } : draw;
					if ( DrawBounds( mesh, call ) is { } bounds )
						fragments.Add( new Fragment( mesh, call, transform, tint, source.LightProbeVolume, bounds ) );
				}
			}
			AddFragments( parent, source.Model, source.Flags, fragments, probes, source.OverlayRenderOrder );
			return;
		}

		if ( local.FindDependency( source.Model, ResourceType.Model ) is not { } path || Model.Load( path ) is not { IsError: false } model ) return;
		var go = CreateObject( parent, source.Model );
		go.LocalTransform = transform;
		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = model;
		renderer.RenderType = Shadows( source.Flags );
		if ( !isModel ) return;
		renderer.BodyGroups = source.MeshGroups( renderer.BodyGroups );
		if ( !string.IsNullOrEmpty( source.Skin ) ) renderer.MaterialGroup = source.Skin;
		renderer.Tint = tint;
	}

	// Compiled aggregates share buffers. The fragments reference draw descriptors in
	// a different order from the draws, and only some have a transform in the table.
	void AddAggregate( GameObject parent, WorldAggregate source, List<ProbeVolume> probes )
	{
		if ( IsHiddenBlocker( (ObjectTypeFlags)source.Flags ) || source.Meshes.Count == 0 || local.ReadDependency( source.Model ) is not { } bytes ) return;
		var file = ModelFile.Read( bytes, local.ReadDependency );
		var draws = file.Meshes.SelectMany( mesh => mesh.DrawCalls.Select( draw => (mesh, draw) ) ).ToArray();
		var bounds = new BBox?[draws.Length];
		var fragments = new List<Fragment>( source.Meshes.Count );
		int next = 0;
		foreach ( var part in source.Meshes )
		{
			var transform = part.HasTransform && next < source.FragmentTransforms.Count
				? MapGeometry.ToTransform( source.FragmentTransforms[next++], Vector3.Zero ) : Transform.Zero;
			int index = file.AggregateDrawCall( part.DrawCall );
			if ( index < 0 ) continue;
			var (mesh, draw) = draws[index];
			var tint = new Color( part.Tint.X, part.Tint.Y, part.Tint.Z, part.Tint.W );
			bounds[index] ??= DrawBounds( mesh, draw );
			if ( bounds[index] is { } box )
				fragments.Add( new Fragment( mesh, draw, transform, tint, part.LightProbeVolume, box ) );
		}

		AddFragments( parent, source.Model, (ObjectTypeFlags)source.Flags, fragments, probes );
	}

	// Instances of the same draw share local bounds, but can fall in different volumes.
	static BBox? DrawBounds( ModelMesh mesh, MeshDrawCall draw )
	{
		if ( draw.IndexCount <= 0 || draw.VertexBuffers.Count == 0 ) return null;
		var binding = draw.VertexBuffers[0];
		var buffer = mesh.VertexBuffers[binding.Buffer];
		if ( buffer.Find( "POSITION" ) is not { } position ) return null;
		var ib = mesh.IndexBuffers[draw.IndexBuffer.Buffer];
		int start = checked(draw.StartIndex + draw.IndexBuffer.Offset / ib.Size);
		int offset = checked(draw.BaseVertex + binding.Offset / buffer.Stride);
		BBox bounds = default;
		for ( int i = 0; i < draw.IndexCount; i++ )
		{
			var v = buffer.Read( position, checked((int)ib[start + i] + offset) );
			var point = new Vector3( v.X, v.Y, v.Z );
			bounds = i == 0 ? new BBox( point, point ) : bounds.AddPoint( point );
		}
		return bounds;
	}

	readonly record struct Fragment( ModelMesh Mesh, MeshDrawCall Draw, Transform Transform, Color InstanceTint, int Handshake, BBox Bounds )
	{
		public int Probe( List<ProbeVolume> probes )
		{
			if ( (Draw.Flags & (MeshDrawFlags.BakedLightingFromLightmap | MeshDrawFlags.BakedLightingFromVertexStream)) != 0 ) return 0;
			if ( Handshake != 0 || probes.Count == 0 ) return Handshake;

			// When the compiler omitted the binding, choose per instance before batching.
			int index = ProbeVolume.Choose( probes, Bounds.Transform( Transform ) );
			return index < 0 ? 0 : probes[index].Handshake;
		}

		public Color Tint => InstanceTint * new Color( Draw.Tint.X, Draw.Tint.Y, Draw.Tint.Z );
	}

	// Draws can share positions while sourcing lightmap UVs or vertex colours from different streams.
	readonly record struct VertexStreams( IReadOnlyList<(int Buffer, int Offset)> Bindings )
	{
		public bool Equals( VertexStreams other ) => Bindings.SequenceEqual( other.Bindings );

		public override int GetHashCode()
		{
			var hash = new HashCode();
			for ( int i = 0; i < Bindings.Count; i++ ) hash.Add( Bindings[i] );
			return hash.ToHashCode();
		}
	}

	static bool IsBaked( MeshDrawCall draw ) => (draw.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0;

	void AddFragments( GameObject parent, string name, ObjectTypeFlags flags, IEnumerable<Fragment> fragments, List<ProbeVolume> probes, int renderOrder = 0 )
	{
		foreach ( var group in fragments.GroupBy( f => (f.Mesh, f.Draw.Material, Streams: new VertexStreams( f.Draw.VertexBuffers ), f.Tint, Probe: f.Probe( probes ), Baked: IsBaked( f.Draw )) ) )
		{
			if ( local.FindMaterial( name, group.Key.Material ) is not { } path ) continue;
			if ( Material.Load( path ) is not { IsError: false } material ) continue;
			// Aggregates submit in the opaque pass. Overlays and refractive surfaces draw after it.
			bool overlay = (flags & ObjectTypeFlags.Overlay) != 0;
			bool sorted = overlay || material.Flags.GetInt( "bWantsFBCopyTexture" ) != 0;
			foreach ( var batch in group.Chunk( sorted ? 1 : AggregateRenderer.MaxFragments ) )
			{
				var infos = sorted ? null : new List<AggregateFragmentInfo>( batch.Length );
				var indices = new int[batch.Sum( f => f.Draw.IndexCount )];
				int offset = 0, first = int.MaxValue, last = 0;
				foreach ( var (part, draw, transform, _, _, bounds) in batch )
				{
					var ib = part.IndexBuffers[draw.IndexBuffer.Buffer];
					int start = checked(draw.StartIndex + draw.IndexBuffer.Offset / ib.Size);
					for ( int i = 0; i < draw.IndexCount; i++ )
					{
						int vertex = checked((int)ib[start + i] + draw.BaseVertex);
						indices[offset++] = vertex;
						first = Math.Min( first, vertex );
						last = Math.Max( last, vertex );
					}
					infos?.Add( new AggregateFragmentInfo( bounds ) { LocalTransform = transform } );
				}

				// Batches share the compiler's vertex buffers. Keep only the range this
				// batch uses, compacting sparse draws just like standalone models.
				int count = checked(last - first + 1);
				List<int> sparse = null;
				if ( count > indices.Length )
				{
					sparse = VmdlImporter.CompactIndices( indices );
					count = sparse.Count;
					first = 0;
				}
				else if ( first != 0 )
				{
					for ( int i = 0; i < indices.Length; i++ ) indices[i] -= first;
				}

				var mesh = new Mesh( material );
				foreach ( var binding in group.Key.Streams.Bindings )
				{
					var vb = group.Key.Mesh.VertexBuffers[binding.Buffer];
					var data = vb.Data.AsMemory( binding.Offset );
					var rows = vb.Fields.Any( field => field.PerInstance ) ? data
						: VmdlImporter.DrawVertices( data, vb.Stride, first, count, 0, sparse );
					mesh.AddVertexStream( vb.Fields, vb.Stride, rows.Span );
				}
				mesh.CreateIndexBuffer( indices.Length, indices );
				mesh.SetIndexRange( 0, batch[0].Draw.IndexCount );
				offset = batch[0].Draw.IndexCount;
				for ( int i = 1; i < batch.Length; i++ )
				{
					mesh.AddSubMesh( material, offset, batch[i].Draw.IndexCount );
					offset += batch[i].Draw.IndexCount;
				}

				var boundsOfMesh = sorted ? batch[0].Bounds : new BBox( group.Key.Mesh.Mins, group.Key.Mesh.Maxs );
				mesh.Bounds = boundsOfMesh;
				var model = Model.Builder.WithName( $"{ResourcePrefix}/aggregate_{models.Count}.vmdl" ).WithViewBounds( boundsOfMesh ).AddMesh( mesh ).Create();
				models.Add( model );
				var go = CreateObject( parent, name );
				if ( sorted )
				{
					go.LocalTransform = batch[0].Transform;
					var surface = go.AddComponent<CompiledMeshRenderer>( false );
					surface.Model = model;
					surface.Tint = group.Key.Tint;
					surface.RenderType = Shadows( flags );
					surface.Lightmapped = group.Key.Baked;
					surface.OverlayOrder = overlay ? renderOrder : null;
					surface.Enabled = true;
					continue;
				}

				var renderer = go.AddComponent<AggregateRenderer>( false );
				renderer.Model = model;
				renderer.Fragments = infos;
				renderer.Tint = group.Key.Tint;
				renderer.RenderType = Shadows( flags );
				renderer.LightProbeHandshake = group.Key.Probe;
				renderer.Lightmapped = group.Key.Baked && parent.Scene.Lightmap?.Textures is not null;
				renderer.Enabled = true;
			}
		}
	}
}
