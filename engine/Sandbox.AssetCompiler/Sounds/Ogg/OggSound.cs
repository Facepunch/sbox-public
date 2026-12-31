using Sandbox.AssetCompiler.Sounds.Flac;
using Sandbox.AssetCompiler.Sounds.Opus;
using Sandbox.AssetCompiler.Sounds.Vorbis;

namespace Sandbox.AssetCompiler.Sounds.Ogg;

/// <summary>Reads what's in an Ogg file.</summary>
static class OggSound
{
	public static SoundSource Read( byte[] file )
	{
		var ogg = new OggFile( file );
		if ( ogg.Streams.Count == 0 ) throw new CompileException( "It isn't an Ogg file" );
		foreach ( var stream in ogg.Streams )
		{
			if ( stream.Packets.Count == 0 ) continue;
			var first = stream.Packets[0].Data.Span;
			if ( first.StartsWith( "OpusHead"u8 ) ) return OggOpus.Read( ogg, stream );
			if ( first.StartsWith( VorbisSetup.HeaderStart ) ) return VorbisFile.Read( file, ogg );
			if ( first.StartsWith( "\u007fFLAC"u8 ) ) return FlacFile.Read( stream );
		}
		throw new CompileException( "It has no Opus, Vorbis or FLAC sound" );
	}
}
