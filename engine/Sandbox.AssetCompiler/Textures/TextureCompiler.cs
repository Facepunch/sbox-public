using Sandbox.AssetCompiler.Textures;

namespace Sandbox.AssetCompiler;

/// <summary>
/// Textures: pictures, colors or given texels, put together, reduced to mips and encoded as the settings in a <c>.vtex</c> say.
/// </summary>
sealed class TextureCompiler : TypeCompiler
{
	public const string VersionName = "Texture Compiler Version";

	public override string Identifier => "CompileTexture";

	public override string Extension => "vtex";

	/// <summary>Stores texels without block compression, to compare those that have it with.</summary>
	internal bool Uncompressed { get; init; }

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [(VersionName, 19)];

	static readonly Dictionary<string, uint> stepVersions = new[] { (Name: SpriteSheet.VersionName, SpriteSheet.Version) }
		.Concat( ImageProcessors.Versions ).Concat( MipProcessors.Versions ).ToDictionary( x => $"{VersionName} {x.Name}", x => x.Item2 );

	/// <summary>The version of a step that only some textures go through.</summary>
	internal static uint VersionOf( string name ) => stepVersions[name];

	public override uint? Fingerprint( string name, uint data ) => stepVersions.TryGetValue( name, out var version ) ? version : base.Fingerprint( name, data );

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;
		new TextureBuilder( context, TextureSettings.Read( context.ReadSource() ), Uncompressed ).Run();
	}
}
