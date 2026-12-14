using Sandbox.Animation;
using System.Buffers.Binary;
using System.IO;
using KV = System.Collections.Generic.Dictionary<string, object>;

namespace Sandbox.Mounting.Source2;

static class LegacyClip
{
	public static Clip Create( Skeleton rig, string path, KV key, KV data, KV animation )
	{
		var clip = Clip.Builder;
		clip.Skeleton = rig;
		var fps = Convert.ToSingle( animation["fps"] );
		clip.IsAdditive = (animation["m_flags"] as KV)?.GetValueOrDefault( "m_bDelta" ) is true;
		var frames = (KV)animation["m_pData"];
		int count = Convert.ToInt32( frames["m_nFrames"] );
		if ( count <= 0 || (long)count * rig.BoneCount > 4 * 1024 * 1024 )
			throw new InvalidDataException( $"Invalid animation dimensions in {path}" );

		// Zero-rate sequences hold the first pose even when the file stores extra frames.
		if ( fps == 0 ) count = 1;
		else clip.FrameRate = fps;

		var bones = rig.Bones.ToDictionary( b => b.Name, b => b.Index, StringComparer.OrdinalIgnoreCase );
		var morphs = new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase );
		var channels = key.Items( "m_dataChannelArray" );
		var decoders = data.Items( "m_decoderArray" );
		var segments = data.Items( "m_segmentArray" );
		var used = new Dictionary<int, Segment>();
		var blocks = frames.Items( "m_frameblockArray" ).Cast<KV>().Select( block =>
		{
			var range = block.Items( "m_segmentIndexArray" ).Select( item =>
			{
				int id = Convert.ToInt32( item );
				if ( used.TryGetValue( id, out var cached ) ) return cached;
				var segment = (KV)segments[id];
				var channel = (KV)channels[Convert.ToInt32( segment["m_nLocalChannel"] )];
				return used[id] = new Segment( (byte[])segment["m_container"], channel, decoders, bones, morphs, count );
			} ).ToArray();
			return (Start: Convert.ToInt32( block["m_nStartFrame"] ), End: Convert.ToInt32( block["m_nEndFrame"] ), Segments: range);
		} ).ToArray();

		var movements = animation.Items( "m_movementArray" ).Cast<KV>().Select( m =>
		{
			var position = m.Items( "position" );
			return (End: Convert.ToInt32( m["endframe"] ), Position: new Vector3( Convert.ToSingle( position[0] ),
				Convert.ToSingle( position[1] ), Convert.ToSingle( position[2] ) ), Angle: Convert.ToSingle( m["angle"] ));
		} ).ToArray();
		int movement = 0;
		var reference = rig.Bones.Select( b => clip.IsAdditive ? Transform.Zero : b.LocalTransform ).ToArray();
		var pose = new Transform[reference.Length];
		for ( int frame = 0; frame < count; ++frame )
		{
			reference.CopyTo( pose, 0 );
			foreach ( var block in blocks )
				if ( frame >= block.Start && frame <= block.End )
					foreach ( var segment in block.Segments ) segment.Read( frame - block.Start, frame, pose );
			if ( clip.IsAdditive )
				for ( int i = 0; i < pose.Length; ++i ) pose[i] = pose[i].WithScale( pose[i].Scale - Vector3.One );
			var motion = Transform.Zero;
			if ( movements.Length > 0 )
			{
				while ( movement + 1 < movements.Length && frame > movements[movement].End ) movement++;
				var from = movement == 0 ? default : movements[movement - 1];
				var to = movements[movement];
				float t = to.End == from.End ? 1 : Math.Clamp( (float)(frame - from.End) / (to.End - from.End), 0, 1 );
				motion = new Transform( Vector3.Lerp( from.Position, to.Position, t ), Rotation.FromYaw( from.Angle + (to.Angle - from.Angle) * t ) );
			}
			clip.AddFrame( pose, motion );
		}
		foreach ( var (name, samples) in morphs ) clip.AddMorphTrack( name, samples );
		foreach ( var entry in animation.Items( "m_eventArray" ).Cast<KV>() )
			ClipEvent.AddLegacy( clip, entry );
		return clip.Create( path );
	}

	sealed class Segment
	{
		readonly byte[] bytes;
		readonly string decoder;
		readonly (int Element, int Bone)[] bindings;
		readonly (int Element, float[] Samples)[] weights;
		readonly int count, start;
		readonly bool constant;

		public Segment( byte[] bytes, KV channel, object[] decoders, Dictionary<string, int> bones, Dictionary<string, float[]> morphs, int frames )
		{
			this.bytes = bytes;
			decoder = (string)((KV)decoders[U16( 0 )])["m_szName"];
			constant = decoder.StartsWith( "CCompressedStatic", StringComparison.Ordinal );
			count = U16( 4 );
			start = 8 + count * 2;
			if ( start > bytes.Length ) throw new InvalidDataException( "Truncated animation segment" );
			var byElement = new Dictionary<int, int>();
			var names = channel.Items( "m_szElementNameArray" );
			var indices = channel.Items( "m_nElementIndexArray" );
			if ( channel["m_szVariableName"] is "Position" or "Angle" or "Scale" )
				for ( int i = 0; i < names.Length; ++i )
					if ( bones.TryGetValue( (string)names[i], out var bone ) ) byElement[Convert.ToInt32( indices[i] )] = bone;
			var matches = new List<(int, int)>();
			for ( int i = 0; i < count; ++i )
				if ( byElement.TryGetValue( U16( 8 + i * 2 ), out var bone ) ) matches.Add( (i, bone) );
			bindings = matches.ToArray();
			var tracks = new List<(int, float[])>();
			if ( channel["m_szVariableName"] is "data" && decoder is "CCompressedStaticFloat" or "CCompressedFullFloat" )
			{
				for ( int i = 0; i < indices.Length; i++ ) byElement[Convert.ToInt32( indices[i] )] = i;
				for ( int i = 0; i < count; i++ )
				{
					if ( !byElement.TryGetValue( U16( 8 + i * 2 ), out var index ) || names[index] is not string name || string.IsNullOrWhiteSpace( name ) || bones.ContainsKey( name ) ) continue;
					if ( !morphs.TryGetValue( name, out var samples ) )
					{
						if ( (long)(morphs.Count + 1) * frames > 4 * 1024 * 1024 ) throw new InvalidDataException( "Too many morph samples" );
						morphs[name] = samples = new float[frames];
					}
					tracks.Add( (i, samples) );
				}
			}
			weights = tracks.ToArray();
		}

		int U16( int p ) => BinaryPrimitives.ReadUInt16LittleEndian( bytes.AsSpan( p ) );
		float F32( int p ) => BinaryPrimitives.ReadSingleLittleEndian( bytes.AsSpan( p ) );
		float F16( int p ) => (float)BinaryPrimitives.ReadHalfLittleEndian( bytes.AsSpan( p ) );
		Vector3 FullVector( int p ) => new( F32( p ), F32( p + 4 ), F32( p + 8 ) );
		Vector3 HalfVector( int p ) => new( F16( p ), F16( p + 2 ), F16( p + 4 ) );

		// Three signed 15-bit components in [-1/sqrt(2), 1/sqrt(2)]. The high bits select the omitted component and sign.
		Rotation Quaternion( int p )
		{
			int a = U16( p ), b = U16( p + 2 ), c = U16( p + 4 );
			static float Component( int word ) => ((word & 0x7fff) - 0x4000) * (0.7071067811865475f / 16384);
			float x = Component( a ), y = Component( b ), z = Component( c );
			float w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
			if ( (c & 0x8000) != 0 ) w = -w;
			return ((a >> 14 & 2) | b >> 15) switch
			{
				0 => new Rotation( x, y, z, w ),
				1 => new Rotation( w, x, y, z ),
				2 => new Rotation( z, w, x, y ),
				_ => new Rotation( y, z, w, x )
			};
		}

		public void Read( int frame, int clipFrame, Transform[] pose )
		{
			foreach ( var (element, samples) in weights )
				samples[clipFrame] = F32( checked(start + ((constant ? 0 : frame * count) + element) * 4) );
			foreach ( var (element, bone) in bindings )
			{
				int index = checked((constant ? 0 : frame * count) + element);
				ref var transform = ref pose[bone];
				checked
				{
					switch ( decoder )
					{
						case "CCompressedStaticVector3":
						case "CCompressedAnimVector3":
							transform.Position = HalfVector( start + index * 6 ); break;
						case "CCompressedStaticFullVector3":
						case "CCompressedFullVector3":
							transform.Position = FullVector( start + index * 12 ); break;
						case "CCompressedDeltaVector3":
							transform.Position = FullVector( start + element * 12 ) + HalfVector( start + count * 12 + index * 6 ); break;
						case "CCompressedStaticQuaternion":
						case "CCompressedAnimQuaternion":
							transform.Rotation = Quaternion( start + index * 6 ); break;
						case "CCompressedFullQuaternion":
							int p = start + index * 16;
							transform.Rotation = new Rotation( F32( p ), F32( p + 4 ), F32( p + 8 ), F32( p + 12 ) ); break;
						case "CCompressedStaticFloat":
						case "CCompressedFullFloat":
							transform.Scale = Vector3.One * F32( start + index * 4 ); break;
						default: throw new InvalidDataException( $"Unsupported bone animation decoder {decoder}" );
					}
				}
			}
		}
	}
}
