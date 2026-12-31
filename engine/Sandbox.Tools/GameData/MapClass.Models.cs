using System;
using System.Globalization;
using Sandbox.AssetCompiler;

namespace Editor;

public partial class MapClass
{
	/// <summary>This class as the model compiler knows it.</summary>
	internal GameDataClass ToGameData() => new( Name, [.. Variables.Select( x => x.ToGameData() )] )
	{
		List = EditorHelpers.FirstOrDefault( x => x.Item1 == "game_data_list" )?.Item2.FirstOrDefault(),
		IsLeftOut = EditorHelpers.Any( x => x.Item1 == "suppress_from_model_kv" ),
	};
}

public partial class MapClassVariable
{
	internal GameDataVariable ToGameData() => new( Name, PropertyTypeOverride ?? SerializedType( PropertyType ), Convert.ToString( EditorDefaultValue(), CultureInfo.InvariantCulture ) )
	{
		IsNullable = (PropertyType is not null && Nullable.GetUnderlyingType( PropertyType ) is not null) || Has( "nullable" ),
		Scaling = Has( "scale_bone_relative" ) ? GameDataScaling.Bone : Has( "scale_world" ) ? GameDataScaling.Model : GameDataScaling.None,
	};

	bool Has( string metadata ) => Metadata.GetValueOrDefault( metadata ) is "true" or "1";
}
