using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.IO;

namespace Sandbox;

internal static partial class VmdlImporter
{
	static TextureFile ReadMorphAtlas( ModelMesh mesh, Func<string, byte[]> readResource, Dictionary<string, TextureFile> atlases )
	{
		if ( mesh.Morphs is not { Width: > 0, Height: > 0, Controllers.Count: > 0 } ) return null;
		var path = MorphAtlasPath( mesh );
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( !atlases.TryGetValue( path, out var file ) )
		{
			var bytes = readResource?.Invoke( path ) ?? throw new FileNotFoundException( $"Missing morph atlas {path}" );
			file = TextureFile.Read( bytes );
			if ( file.Format == Borealis.Vulkan.Format.Unknown || file.Dimension != Borealis.Vulkan.TextureDimension.Texture2D
				|| file.Width == 0 || file.Height == 0 || file.TopMip != 0 )
				throw new InvalidDataException( $"Morph atlas {path} requires a supported 2D texture with a complete base mip (format {file.SourceFormat}, {file.Dimension}, {file.Width}x{file.Height}, top mip {file.TopMip})." );
			atlases.Add( path, file );
		}
		return file;
	}

	static string MorphAtlasPath( ModelMesh mesh ) => string.IsNullOrEmpty( mesh.Morphs.TextureAtlas ) ? mesh.MorphTexture : mesh.Morphs.TextureAtlas;

	static readonly MorphBundle EmptyBundle = new( 0, 0, [], [] );

	static MorphSet MorphRows( ModelMesh mesh, TextureFile atlas, int firstVertex, int count )
	{
		var source = mesh.Morphs;
		int first = firstVertex / source.Width;
		int end = checked((firstVertex + count + source.Width - 1) / source.Width);
		var morphs = new List<MorphData>();
		var types = source.BundleTypes;
		int position = types.Count == 0 ? 0 : -1;
		int normal = types.Count == 0 ? 1 : -1;
		for ( int i = 0; i < types.Count; i++ )
		{
			if ( position < 0 && types[i] == MorphBundleType.PositionSpeed ) position = i;
			if ( normal < 0 && types[i] == MorphBundleType.NormalWrinkle ) normal = i;
		}
		foreach ( var morph in source.Morphs )
		{
			var rects = new List<MorphRect>();
			foreach ( var rect in morph.Rects )
			{
				int top = Math.Max( first, rect.YTopDst );
				int bottom = Math.Min( end, rect.YTopDst + (int)MathF.Round( rect.VHeightSrc * atlas.Height ) );
				if ( bottom <= top ) continue;
				float offset = (float)(top - rect.YTopDst) / atlas.Height;
				var bundles = rect.Bundles;
				if ( bundles.Length != 2 || position != 0 || normal != 1 )
				{
					bundles = [(uint)position < bundles.Length ? bundles[position] : EmptyBundle,
						(uint)normal < bundles.Length ? bundles[normal] : EmptyBundle];
				}
				rects.Add( rect with
				{
					YTopDst = top - first,
					VHeightSrc = (float)(bottom - top) / atlas.Height,
					Bundles = offset == 0 ? bundles : bundles.Select( b => b with { VTopSrc = b.VTopSrc + offset } ).ToArray()
				} );
			}
			if ( rects.Count > 0 ) morphs.Add( new MorphData( morph.Name, rects.ToArray() ) );
		}

		if ( morphs.Count == 0 ) return null;

		return new MorphSet
		{
			Width = source.Width,
			Height = end - first,
			AtlasFile = atlas,
			TextureAtlas = MorphAtlasPath( mesh ),
			Morphs = morphs,
			BundleTypes = [MorphBundleType.PositionSpeed, MorphBundleType.NormalWrinkle],
			Controllers = source.Controllers,
			FlexDescs = source.FlexDescs,
			Rules = source.Rules
		};
	}
}
