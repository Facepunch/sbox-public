using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.IO;

namespace Sandbox;

internal static partial class VmdlImporter
{
	internal static Model Load( string name, byte[] bytes, Func<string, byte[]> readResource, Func<string, Material> resolveMaterial )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( resolveMaterial );
		var builder = Model.Builder.WithName( name );
		int bodyCount = 0;
		Dictionary<int, Vector3> massCenters = null;
		Dictionary<string, string> clothParents = null;
		var import = new ModelFile.ImportData( physics =>
		{
			bodyCount += AddPhysics( builder, physics, bodyCount, ref massCenters );
			ReadClothParents( physics, ref clothParents );
		} );
		var file = import.Read( bytes, readResource );
		Material fallback = null;
		Material DefaultSurface() => fallback ??= Material.Load( "materials/dev/primary_white.vmat" );

		var skins = file.MaterialGroups.Select( group => group.Materials.Select( resolveMaterial ).ToArray() ).ToArray();
		var defaults = new Dictionary<string, Material>( StringComparer.OrdinalIgnoreCase );
		if ( skins.Length > 0 )
		{
			for ( int slot = 0; slot < skins[0].Length; slot++ )
			{
				// Some default materials are absent from the game. Use a shipped skin for the same slot.
				skins[0][slot] ??= skins.Select( skin => skin.ElementAtOrDefault( slot ) ).FirstOrDefault( m => m is not null );
				var path = file.MaterialGroups[0].Materials[slot];
				if ( !string.IsNullOrEmpty( path ) ) defaults.TryAdd( path, skins[0][slot] );
			}
		}

		builder.WithHullBounds( new BBox( import.HullBounds.Mins, import.HullBounds.Maxs ) );
		builder.WithViewBounds( new BBox( import.ViewBounds.Mins, import.ViewBounds.Maxs ) );
		for ( int lod = 0; lod < Math.Min( 8, file.LodSwitchDistances.Count ); lod++ )
			builder.WithLodDistance( lod, file.LodSwitchDistances[lod] );

		var skeleton = file.Skeleton;
		var bindPose = skeleton.BindPose();
		for ( int i = 0; i < skeleton.Count; i++ )
		{
			var parent = skeleton.Parents[i];
			var parentName = parent < 0 ? null : skeleton.Names[parent];
			if ( parentName is null && clothParents?.TryGetValue( skeleton.Names[i], out var driver ) == true
				&& skeleton.Names.Take( i ).Contains( driver, StringComparer.OrdinalIgnoreCase ) )
				parentName = driver;
			var radius = i < skeleton.Spheres.Count ? skeleton.Spheres[i] : 0;
			builder.AddBone( skeleton.Names[i], bindPose[i].Translation, System.Numerics.Quaternion.CreateFromRotationMatrix( bindPose[i] ), new BBox( -Vector3.One * radius, Vector3.One * radius ),
				parentName );
		}

		var hitboxProperties = AddHitboxes( builder, import.HitboxSets );

		var morphAtlases = new Dictionary<string, TextureFile>( StringComparer.OrdinalIgnoreCase );
		for ( int i = 0; i < file.Meshes.Count; i++ )
		{
			var source = file.Meshes[i];
			var bones = file.MeshBoneToModelBone( i );
			var atlas = ReadMorphAtlas( source, readResource, morphAtlases );
			int vertexId = 0;
			foreach ( var draw in source.DrawCalls )
			{
				int firstVertexId = vertexId;
				vertexId = checked(vertexId + draw.VertexCount);
				if ( draw.IndexCount == 0 || draw.VertexBuffers.Count == 0 ) continue;
				var material = string.IsNullOrEmpty( draw.Material ) ? null : (defaults.TryGetValue( draw.Material, out var skin ) ? skin : resolveMaterial( draw.Material )) ?? DefaultSurface();
				AddDraw( builder, source, draw, bones, material, atlas, firstVertexId );
			}
		}

		for ( int i = 0; i < skins.Length; i++ )
		{
			var variant = builder.AddMaterialGroup( file.MaterialGroups[i].Name );
			for ( int slot = 0; slot < skins[i].Length; slot++ )
				variant.AddMaterial( skins[i][slot] ?? skins[0].ElementAtOrDefault( slot ) ?? DefaultSurface() );
		}

		var model = builder.CreateInternal( native =>
		{
			if ( file.KeyValues.Length > 0 ) WriteModelKeys( native, file.KeyValues );
			AddAttachments( native, import.Attachments );
			if ( file.MeshGroups.Count == 0 ) return;

			foreach ( var group in file.MeshGroups )
				native.AddMeshGroup( group );
			native.SetDefaultMeshGroupMask( file.DefaultMeshGroupMask );
		} );
		if ( model is null ) return null;

		// The runtime body descriptor has no mass-center fields. Keep overrides on the model physics parts.
		if ( massCenters is not null && model.Physics is { } physics )
		{
			foreach ( var (index, center) in massCenters )
			{
				physics.Parts[index].OverrideMassCenter = true;
				physics.Parts[index].MassCenterOverride = center;
			}
		}

		if ( file.MeshGroups.Count > 0 )
		{
			model.SetBodyParts( file.BodyGroups.Select( ( group, i ) => new Model.BodyPart
			{
				Index = i,
				Name = group.Name,
				Mask = group.Mask,
				Choices = group.Choices.Select( ( mask, c ) => new Model.BodyPart.Choice( group.ChoiceNames[c], mask ) ).ToArray()
			} ).ToList() );
		}

		ApplyHitboxProperties( model, hitboxProperties );
		foreach ( var mesh in file.Meshes )
		{
			if ( mesh.Morphs is not { } morphs ) continue;
			foreach ( var controller in morphs.Controllers )
				model.Morphs.AddControllerRange( controller.Name, controller.Min );
		}
		return model;
	}

	static void AddDraw( ModelBuilder builder, ModelMesh source, MeshDrawCall draw, int[] bones, Material material, TextureFile atlas, int firstVertexId )
	{
		var primitive = draw.Primitive switch
		{
			PrimitiveKind.Triangles => MeshPrimitiveType.Triangles,
			PrimitiveKind.TriangleStrip => MeshPrimitiveType.TriangleStrip,
			PrimitiveKind.Lines => MeshPrimitiveType.Lines,
			PrimitiveKind.LineStrip => MeshPrimitiveType.LineStrip,
			PrimitiveKind.Points => MeshPrimitiveType.Points,
			_ => throw new InvalidDataException( $"Unsupported mesh primitive {draw.Primitive}" )
		};
		var mesh = new Mesh( source.Name, material, primitive ) { Bounds = new BBox( source.Mins, source.Maxs ) };
		if ( bones.Length > 0 )
		{
			mesh.Buffers.BoneWeightCount = source.BoneWeightCount;
			mesh.Buffers.BonePalette = bones;
		}
		var buffer = source.IndexBuffers[draw.IndexBuffer.Buffer];
		int first = checked(draw.StartIndex + draw.IndexBuffer.Offset / buffer.Size);
		if ( first < 0 || draw.IndexCount < 0 || draw.IndexCount > buffer.Count - first )
			throw new InvalidDataException( "Draw exceeds its index buffer" );
		var indices = new int[draw.IndexCount];
		int maxIndex = -1;
		for ( int i = 0; i < indices.Length; i++ )
		{
			indices[i] = checked((int)buffer[first + i]);
			maxIndex = Math.Max( maxIndex, indices[i] );
		}

		if ( atlas is not null && maxIndex >= draw.VertexCount )
			throw new InvalidDataException( "Morph draw index outside its vertex range" );
		mesh.Buffers.CompiledMorphs = atlas is null ? null : MorphRows( source, atlas, firstVertexId, draw.VertexCount );

		// Morph texels address vertices across draws. Keep the columns of a partial first row.
		int padding = mesh.Buffers.CompiledMorphs is null ? 0 : firstVertexId % source.Morphs.Width;
		int count = draw.VertexCount;
		List<int> sparse = null;
		if ( mesh.Buffers.CompiledMorphs is null && (maxIndex != count - 1 || count > indices.Length) )
		{
			// Some draws address a subset of a shared buffer with non-local indices.
			sparse = CompactIndices( indices );
			count = sparse.Count;
		}
		if ( padding != 0 )
			for ( int i = 0; i < indices.Length; i++ ) indices[i] = checked(indices[i] + padding);

		bool trace = (source.LodMask & 1) != 0 && primitive == MeshPrimitiveType.Triangles;
		foreach ( var binding in draw.VertexBuffers )
		{
			var vb = source.VertexBuffers[binding.Buffer];
			var data = vb.Data.AsSpan( binding.Offset );
			if ( vb.Fields.Any( f => f.PerInstance ) )
			{
				mesh.AddVertexStream( vb.Fields, vb.Stride, data[..(data.Length / vb.Stride * vb.Stride)] );
				continue;
			}

			var rows = DrawVertices( data, vb.Stride, draw.BaseVertex, count, padding, sparse );
			mesh.AddVertexStream( vb.Fields, vb.Stride, rows );
			if ( trace && vb.Find( "POSITION" ) is { } position )
			{
				var vertices = new Vector3[count + padding];
				for ( int i = 0; i < vertices.Length; i++ )
				{
					var v = position.Read( rows.Slice( i * vb.Stride, vb.Stride )[position.Offset..] );
					vertices[i] = new Vector3( v.X, v.Y, v.Z );
				}
				builder.AddTraceMesh( vertices.AsSpan(), indices.AsSpan() );
				trace = false;
			}
		}
		mesh.CreateIndexBuffer( indices.Length, indices );
		builder.AddMesh( mesh, source.LodMask, source.MeshGroupMask );
	}

	static ReadOnlySpan<byte> DrawVertices( ReadOnlySpan<byte> data, int stride, int first, int count, int padding, List<int> sparse )
	{
		if ( sparse is not null )
		{
			var rows = new byte[checked(count * stride)];
			for ( int i = 0; i < count; i++ )
				data.Slice( checked((first + sparse[i]) * stride), stride ).CopyTo( rows.AsSpan( i * stride ) );
			return rows;
		}

		var vertices = data.Slice( checked(first * stride), checked(count * stride) );
		if ( padding == 0 ) return vertices;

		var padded = new byte[checked((count + padding) * stride)];
		for ( int i = 0; i < padding; i++ )
			vertices[..stride].CopyTo( padded.AsSpan( i * stride ) );
		vertices.CopyTo( padded.AsSpan( padding * stride ) );
		return padded;
	}

	static List<int> CompactIndices( int[] indices )
	{
		var local = new Dictionary<int, int>();
		var vertices = new List<int>();
		for ( int i = 0; i < indices.Length; i++ )
		{
			var index = indices[i];
			if ( !local.TryGetValue( index, out var mapped ) )
			{
				mapped = vertices.Count;
				local.Add( index, mapped );
				vertices.Add( index );
			}
			indices[i] = mapped;
		}
		return vertices;
	}

	static void WriteModelKeys( NativeEngine.ModelBuilder builder, string text )
	{
		// The engine converts model keys through v3 itself. CS2 and Deadlock ship v4.
		int header = text.IndexOf( "-->", StringComparison.Ordinal );
		if ( header < 0 || !text.AsSpan( 0, header ).Contains( "format:vmdlkeys4:", StringComparison.Ordinal ) )
		{
			builder.SetModelKeyValueText( text );
			return;
		}

		// Read v4 as generic KV3 and transfer only the constraint types the pose solver understands.
		if ( !text.Contains( "BoneConstraintList", StringComparison.Ordinal ) ) return;
		// Deadlock uses the newer resource_name flag in its game data.
		var body = text.AsSpan( header + 3 ).TrimStart().ToString().Replace( "resource_name:\"", "resource:\"" );
		var source = NativeEngine.EngineGlue.LoadKeyValues3( body );
		if ( source.IsNull ) return;

		var data = KeyValues3.Create();
		try
		{
			var list = source.FindMember( "BoneConstraintList" );
			if ( list.IsNull || !list.IsArray() ) return;

			var constraints = data.FindOrCreateMember( "BoneConstraintList" );
			constraints.SetToEmptyArray();
			for ( int i = 0; i < list.GetArrayLength(); i++ )
			{
				var item = list.GetArrayElement( i );
				if ( item.GetMemberString( "_class" ) is "CPointConstraint" or "COrientConstraint" or "CQuaternionConstraint"
					or "CAimConstraint" or "CTwistConstraint" or "CTiltTwistConstraint" or "CMorphConstraint"
					or "CParentConstraint" or "CBoneConstraintPoseSpaceMorph" or "CBoneConstraintPoseSpaceBone" )
					constraints.ArrayAddToTail().CopyFrom( item );
			}
			if ( !builder.SetModelKeyValues( data ) )
				throw new InvalidDataException( "Could not serialize model constraints." );
		}
		finally
		{
			data.DeleteThis();
			source.DeleteThis();
		}
	}

	static void AddAttachments( NativeEngine.ModelBuilder builder, List<Dictionary<string, object>> attachments )
	{
		if ( attachments.Count == 0 ) return;
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var entry in attachments )
		{
			if ( entry.GetValueOrDefault( "value" ) is not Dictionary<string, object> value ||
				value.GetValueOrDefault( "m_name" ) is not string name || !seen.Add( name ) ) continue;

			var count = (int)Kv.Number( value.GetValueOrDefault( "m_nInfluences" ) );
			if ( count is < 1 or > 3 ||
				value.GetValueOrDefault( "m_influenceNames" ) is not object[] names || names.Length < count ||
				value.GetValueOrDefault( "m_vInfluenceOffsets" ) is not object[] offsets || offsets.Length < count ||
				value.GetValueOrDefault( "m_vInfluenceRotations" ) is not object[] rotations || rotations.Length < count ) continue;

			var weights = value.GetValueOrDefault( "m_influenceWeights" ) as object[];
			var roots = value.GetValueOrDefault( "m_bInfluenceRootTransform" ) as object[];
			var flags = value.GetValueOrDefault( "m_influenceFlags" ) as object[];
			var ignoreRotation = value.GetValueOrDefault( "m_bIgnoreRotation" ) is true;
			for ( int i = 0; i < count; i++ )
			{
				var root = flags?.ElementAtOrDefault( i ) is string flag
					? !flag.Equals( "ATTACHMENT_INFLUENCE_FLAGS_NONE", StringComparison.OrdinalIgnoreCase )
					: roots?.ElementAtOrDefault( i ) is true;
				var bone = root ? "" : names[i] as string;
				// The native model resolves missing bones and renormalizes the remaining weights.
				if ( bone is null ) continue;
				var weight = (float)Kv.Number( weights?.ElementAtOrDefault( i ), 1 );
				builder.AddRunTimeAttachment( name, bone, Kv.Vector3( offsets[i] ), Kv.Quaternion( rotations[i] ), weight, ignoreRotation );
			}
		}
	}
}
