using System;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Ordinary editable graphs built with the same validated operations as a blank canvas.</summary>
internal static class GraphTemplates
{
	internal static readonly string[] Names = ["Textured Surface", "Rim Light", "Weathered Metal", "Screen Tint"];

	internal static GraphDocument Create( string name )
	{
		var doc = name == "Screen Tint" ? GraphDocument.CreatePostProcess() : GraphDocument.Create();
		var output = doc.MaterialOutput;
		GraphNode Add( string kind ) => doc.AddNode( kind );
		void Link( GraphNode target, string port, GraphNode from, string socket = "Result" ) =>
			doc.Connect( target.Id, port, from.Id, socket );

		GraphNode Tint()
		{
			var tint = Add( "Color" );
			doc.SetConstant( tint, [0.4f, 0.7f, 1, 1] );
			doc.SetMaterialParameter( tint, "Tint", false );
			return tint;
		}

		switch ( name )
		{
			case "Textured Surface":
				var image = Add( "TextureSampler" );
				doc.SetTextureName( image, "BaseColor" );
				Link( output, "Albedo", image );
				var roughness = Add( "Float" );
				doc.SetConstant( roughness, [0.45f] );
				doc.SetMaterialParameter( roughness, "Roughness", false );
				Link( output, "Roughness", roughness );
				break;
			case "Rim Light":
			case "Screen Tint":
				var mix = Add( "Multiply" );
				var screen = name == "Screen Tint";
				Link( mix, "A", screen ? doc.NodeModels.First( n => n.Kind == "SceneColor" ) : Add( "Fresnel" ) );
				Link( mix, "B", Tint() );
				if ( !screen ) doc.SetInput( output, "Albedo", [0.03f, 0.04f, 0.06f] );
				Link( output, screen ? "Albedo" : "Emission", mix );
				break;
			case "Weathered Metal":
				var mask = Add( "ValueNoise" );
				doc.SetInput( mask, "Scale", [8] );
				var layers = Add( "LayerBlend" );
				Link( layers, "Mask", mask );
				doc.SetInput( layers, "AAlbedo", [0.7f, 0.65f, 0.6f] );
				doc.SetInput( layers, "BAlbedo", [0.35f, 0.085f, 0.02f] );
				doc.SetInput( layers, "AMetalness", [1] );
				doc.SetInput( layers, "ARoughness", [0.18f] );
				foreach ( var channel in new[] { "Albedo", "Metalness", "Roughness" } ) Link( output, channel, layers, channel );
				break;
			default: throw new ArgumentException( $"Choose {string.Join( ", ", Names )}." );
		}
		GraphLayout.PlaceNodes( doc, doc.NodeModels.ToArray() );
		return doc;
	}
}
