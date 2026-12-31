using System.Text.Json;
using Borealis.Source2.Sounds;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>
/// Compiles sounds (.vsnd) from wav, mp3, ogg, flac and opus files, as the .meta file beside them says. Samples become
/// Opus unless that's no smaller, and files that are compressed already are kept as they are when nothing changes them.
/// </summary>
sealed class SoundCompiler : TypeCompiler
{
	public override string Identifier => "CompileSound";

	public override string Extension => "vsnd";

	public override IReadOnlyList<string> SourceExtensions { get; } = ["mp3", "wav", "ogg", "flac", "opus"];

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("Sound Compiler Version", 4)];

	/// <summary>A .vsnd is only a name. What it's compiled from is the first of these beside it.</summary>
	static readonly string[] besideName = [".wav", ".mp3", ".ogg", ".flac", ".opus"];

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;

		var path = context.Source.FullPath;
		var data = context.ReadSource();
		if ( Path.GetExtension( path ).Equals( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
		{
			(path, data) = besideName.Select( x => Path.ChangeExtension( path, x ) ).Select( x => (x, context.ReadInput( x, optional: true )) ).FirstOrDefault( x => x.Item2 is not null );
			if ( data is null ) throw new CompileException( "There's no wav, mp3, ogg, flac or opus file beside it" );
		}

		var settings = ReadSettings( context, path + ".meta" );
		var source = SoundSource.Read( data, Path.GetExtension( path ) );
		Write( context, SoundProcessor.Process( source, settings, x => context.Warning( x ), context.Token ) );
		if ( settings.Visemes is not null ) context.WriteBlock( "LIPS", settings.Visemes );
		if ( settings.Subtitles is not null ) context.WriteBlock( "SUBT", settings.Subtitles );
	}

	static SoundSettings ReadSettings( CompileContext context, string path )
	{
		var text = context.ReadInputText( path, optional: true );
		if ( string.IsNullOrWhiteSpace( text ) ) return new SoundSettings();
		try
		{
			return SoundSettings.Read( text );
		}
		catch ( JsonException exception )
		{
			context.Warning( $"{Path.GetFileName( path )} can't be read, so the sound is compiled as if it had none: {exception.Message}" );
			return new SoundSettings();
		}
	}

	static void Write( CompileContext context, CompiledSound sound )
	{
		context.ResourceVersion = sound.Encoding is SoundEncoding.Opus or SoundEncoding.Vorbis ? 5 : 4;
		var data = context.Data;
		data.Write( (ushort)sound.Rate );
		data.Write( (byte)sound.Encoding );
		data.Write( (byte)sound.Channels );
		data.Write( sound.LoopStart );
		data.Write( sound.Frames );
		data.Write( sound.Duration );
		data.Allocate( 4 );
		var header = data.Allocate( 8 );
		data.Write( sound.Data.Length );
		var seekTable = data.Allocate( 8 );
		data.Allocate( 4 );
		data.Write( sound.LoopEnd );

		data.SetArray( header, data.WriteArray<byte>( sound.Header, 4 ), sound.Header.Length );
		data.SetArray( seekTable, data.WriteArray<uint>( sound.SeekTable, 4 ), sound.SeekTable.Length );
		context.Streaming.Write( sound.Data.Span );
	}
}
