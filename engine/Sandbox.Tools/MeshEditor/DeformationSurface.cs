using HalfEdgeMesh;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using static Editor.MeshEditor.MeshDeformationExtensions;

namespace Editor.MeshEditor;

/// <summary>Control vertices followed by the samples of each subdivided face, in mesh order.</summary>
public sealed class DeformationSurface
{
	readonly record struct Patch( FaceHandle Face, int Start, int Count, Vector3[] Offsets );
	readonly PolygonMesh _mesh;
	readonly List<Patch> _patches = [];
	readonly Vector3[] _cage;
	readonly bool _legacy;
	PolygonMesh _preview;
	VertexHandle[] _vertices;
	FaceHandle[] _faces;

	public Vector3[] Source { get; }
	internal int VertexCount { get; }

	public DeformationSurface( MeshComponent component )
	{
		_mesh = component.Mesh;
		var vertices = component.ReadDeformationSource();
		VertexCount = vertices?.Length ?? 0;
		if ( VertexCount == 0 ) return;

		var data = component.MeshEditorData.Value?["Subdivision"];
		if ( data is not null and not JsonArray ) return;
		var saved = (JsonArray)data;
		// Earlier stacks moved only control vertices, leaving the original sculpt in place.
		_legacy = saved is null;
		int count = VertexCount;
		int largest = 0;
		foreach ( var face in _mesh.FaceHandles )
		{
			int size = _mesh.GetSubdivisionSampleCount( face );
			if ( size == 0 ) continue;

			Vector3[] offsets = [];
			if ( saved is null )
				offsets = _mesh.GetSubdivisionOffsets( face ).ToArray();
			else
			{
				if ( _patches.Count >= saved.Count ) return;
				if ( saved[_patches.Count] is { } entry )
				{
					if ( entry is not JsonValue value || !value.TryGetValue<string>( out var encoded ) ) return;
					offsets = Decompress( encoded, size );
					if ( offsets is null ) return;
				}
			}

			if ( offsets.Length != 0 && offsets.Length != size ) return;
			_patches.Add( new( face, count, size, offsets ) );
			count += size;
			largest = Math.Max( largest, size );
		}

		if ( saved is not null && saved.Count != _patches.Count ) return;
		if ( _patches.Count == 0 )
		{
			Source = vertices;
			return;
		}

		_cage = new Vector3[largest];
		Source = new Vector3[count];
		vertices.CopyTo( Source, 0 );

		// Restore the rest pose on the preview so the normal subdivision rules resolve shared seams.
		var rest = _mesh;
		if ( component.Deformation is not null )
		{
			rest = GetPreview();
			using var stroke = new PolygonMesh.DisplacementStroke( rest );
			Write( Source, stroke );
		}

		for ( int i = 0; i < _patches.Count; i++ )
		{
			var patch = _patches[i];
			var face = rest == _mesh ? patch.Face : _faces[i];
			rest.EvaluateSubdivisionPositions( face, Source.AsSpan( patch.Start, patch.Count ), includeDetail: true );
		}
	}

	internal JsonArray Save()
	{
		if ( _patches.Count == 0 ) return null;
		var saved = new JsonArray();
		foreach ( var patch in _patches )
			saved.Add( patch.Offsets.Length == 0 ? null : Compress( patch.Offsets ) );
		return saved;
	}

	public bool IsCurrent() => _mesh.VertexHandles.Count() == VertexCount
		&& _patches.TrueForAll( p => _mesh.GetSubdivisionSampleCount( p.Face ) == p.Count );

	public PolygonMesh GetPreview()
	{
		if ( _preview is not null ) return _preview;
		_preview = new PolygonMesh { Transform = _mesh.Transform };
		_preview.MergeMesh( _mesh, Transform.Zero, out var map, out _, out var faces );
		_vertices = _mesh.VertexHandles.Select( v => map[v] ).ToArray();
		_faces = _patches.Select( p => faces[p.Face] ).ToArray();
		return _preview;
	}

	// The moved control vertices already account for the linear part of the deformation.
	ReadOnlySpan<Vector3> Offsets( PolygonMesh mesh, FaceHandle face, Patch patch, Vector3[] positions )
	{
		if ( positions == Source ) return patch.Offsets;
		var result = _cage.AsSpan( 0, patch.Count );
		mesh.EvaluateSubdivisionPositions( face, result, includeDetail: false );
		for ( int i = 0; i < result.Length; i++ )
			result[i] = positions[patch.Start + i] - result[i];
		return patch.Offsets.Length == 0 && !result.ContainsAnyExcept( Vector3.Zero ) ? default : result;
	}

	public bool Matches( Vector3[] positions )
	{
		int index = 0;
		foreach ( var vertex in _mesh.VertexHandles )
			if ( !_mesh.GetVertexPosition( vertex ).AlmostEqual( positions[index++], 0.001f ) ) return false;

		if ( _legacy ) return true;
		foreach ( var patch in _patches )
		{
			var actual = _mesh.GetSubdivisionOffsets( patch.Face );
			if ( !actual.IsEmpty && actual.Length != patch.Count ) return false;
			var expected = Offsets( _mesh, patch.Face, patch, positions );
			for ( int i = 0; i < patch.Count; i++ )
			{
				var a = actual.IsEmpty ? default : actual[i];
				var b = expected.IsEmpty ? default : expected[i];
				if ( !a.AlmostEqual( b, 0.001f ) ) return false;
			}
		}
		return true;
	}

	public void Write( Vector3[] positions, PolygonMesh.DisplacementStroke stroke = null )
	{
		var mesh = stroke is null ? _mesh : GetPreview();
		if ( stroke is null )
		{
			int index = 0;
			foreach ( var vertex in mesh.VertexHandles )
				mesh.SetVertexPosition( vertex, positions[index++] );
		}
		else
		{
			for ( int i = 0; i < _vertices.Length; i++ )
				stroke.SetVertexPosition( _vertices[i], positions[i] );
		}

		for ( int i = 0; i < _patches.Count; i++ )
		{
			var patch = _patches[i];
			var face = stroke is null ? patch.Face : _faces[i];
			// A moved corner or an edited neighbor invalidates the cached surface.
			if ( stroke is not null && positions != Source && mesh.HasSubdivisionPositions( face, positions.AsSpan( patch.Start, patch.Count ) ) )
				continue;

			var offsets = Offsets( mesh, face, patch, positions );
			if ( mesh.GetSubdivisionOffsets( face ).SequenceEqual( offsets ) ) continue;
			if ( offsets.IsEmpty ) mesh.ClearSubdivisionOffsets( face );
			else offsets.CopyTo( stroke is null ? mesh.EditSubdivisionOffsets( face ) : stroke.EditOffsets( face ) );
		}
	}
}
