using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler.Sounds.Ogg;

namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>Reads Ogg Vorbis files.</summary>
static class VorbisFile
{
	/// <summary>The runtime plays files up to these.</summary>
	const int MostRate = ushort.MaxValue, MostChannels = 2;

	/// <summary>One of several sounds that play one after another.</summary>
	/// <param name="Skip">How many of the samples its packets make come before it.</param>
	sealed record Part( VorbisSetup Setup, List<VorbisPacket> Packets, int Skip, int Frames );

	public static SoundSource Read( byte[] file, OggFile ogg )
	{
		var parts = new List<Part>();
		var whole = !ogg.Damaged;
		foreach ( var streams in ogg.Streams.GroupBy( x => x.Part ) )
		{
			var stream = streams.FirstOrDefault( x => x.Packets.Count > 0 && x.Packets[0].Data.Span.StartsWith( VorbisSetup.HeaderStart ) );
			if ( stream is null )
			{
				whole = false;
				continue;
			}
			parts.Add( ReadPart( stream, ref whole ) );
		}

		var (rate, channels) = (parts[0].Setup.Rate, parts[0].Setup.Channels);
		var frames = parts.Sum( x => (long)x.Frames );
		if ( parts.Exists( x => x.Setup.Rate != rate || x.Setup.Channels != channels ) )
		{
			throw new CompileException( "It has several sounds one after another, with different rates or channels" );
		}
		if ( frames * channels > Array.MaxLength ) throw new CompileException( "The sound is too long" );
		var original = whole && rate <= MostRate && channels <= MostChannels ? new CompiledSound( SoundEncoding.Vorbis, rate, channels, (int)frames, file ) : null;
		return new SoundSource( rate, channels, (int)frames, original, () => Decode( parts, (int)frames * channels ) );
	}

	static float[] Decode( List<Part> parts, int count )
	{
		var samples = new float[count];
		var at = 0;
		foreach ( var part in parts )
		{
			var length = part.Frames * part.Setup.Channels;
			VorbisDecoder.Decode( part.Setup, part.Packets, part.Skip, samples.AsMemory( at, length ) );
			at += length;
		}
		return samples;
	}

	/// <param name="whole">Cleared if the file says it has more sound than there is.</param>
	static Part ReadPart( OggStream stream, ref bool whole )
	{
		if ( stream.Packets.Count < 3 ) throw new CompileException( "There's no Vorbis sound in it" );
		var setup = new VorbisSetup( stream.Packets[0].Data.Span, stream.Packets[2].Data.Span );
		var packets = new List<VorbisPacket>( stream.Packets.Count - 3 );
		var samples = 0L;
		var last = 0;

		// Where the first page with sound says it ends says where the sound starts
		var start = -1L;
		var skip = 0L;
		foreach ( var packet in stream.Packets.Skip( 3 ) )
		{
			var bits = new VorbisBits( packet.Data.Span );
			if ( setup.TryReadMode( ref bits, out var mode ) )
			{
				var size = setup.Size( mode );
				packets.Add( new VorbisPacket( packet.Data, size, (int)samples ) );
				if ( last > 0 ) samples += (last + size) / 4;
				last = size;
				if ( samples > int.MaxValue - setup.Long ) throw new CompileException( "The sound is too long" );
			}
			if ( start >= 0 || packet.Position < 0 ) continue;
			start = Math.Max( 0, packet.Position - samples );
			if ( !packet.Last ) skip = Math.Max( 0, samples - packet.Position );
		}
		var frames = samples - skip;
		if ( stream.Length >= 0 )
		{
			var length = stream.Length - Math.Max( 0, start );
			whole &= length <= frames;
			frames = Math.Clamp( length, 0, frames );
		}
		return new Part( setup, packets, (int)skip, (int)frames );
	}
}
