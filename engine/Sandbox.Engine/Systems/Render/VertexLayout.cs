using NativeEngine;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// Allows for the definition of custom vertex layouts
/// </summary>
[Expose]
public static class VertexLayout
{
	static readonly ConditionalWeakTable<Type, Borealis.Source2.Models.VertexField[]> fields = new();

	/// <summary>
	/// A vertex struct's fields as its layout names them (semantic, index, format, offset), without Source 2's render
	/// device: what a mesh's vertex buffer keeps to read its bytes back.
	/// </summary>
	internal static Borealis.Source2.Models.VertexField[] FieldsOf( Type t )
	{
		return fields.GetValue( t, Describe );
	}

	private static Borealis.Source2.Models.VertexField[] Describe( Type t )
	{
		var described = new List<Borealis.Source2.Models.VertexField>();
		List<string> slots = new();

		int offset = 0;
		bool packedBones = false, packedWeights = false;
		foreach ( var f in t.GetFields( System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic ) )
		{
			var attr = f.GetCustomAttribute<BaseAttribute>();
			if ( attr == null )
			{
				throw new System.NotImplementedException( $"Vertex struct '{t.FullName}' is missing layout attributes on '{f.Name}'" );
			}

			Type fieldType = f.FieldType;
			int size = fieldType.GetManagedSize();
			if ( fieldType == typeof( ulong ) )
			{
				// A 64-bit field may have alignment padding after the previous attribute.
				offset = Marshal.OffsetOf( t, f.Name ).ToInt32();
				packedBones |= attr is BlendIndices;
				packedWeights |= attr is BlendWeight;
			}

			ColorFormat format = fieldType switch
			{
				Type x when x == typeof( float ) => ColorFormat.COLOR_FORMAT_R32_FLOAT,
				Type x when x == typeof( Vector2 ) => ColorFormat.COLOR_FORMAT_R32G32_FLOAT,
				Type x when x == typeof( Vector3 ) => ColorFormat.COLOR_FORMAT_R32G32B32_FLOAT,
				Type x when x == typeof( Vector4 ) => ColorFormat.COLOR_FORMAT_R32G32B32A32_FLOAT,
				Type x when x == typeof( global::Color ) => ColorFormat.COLOR_FORMAT_R32G32B32A32_FLOAT,
				Type x when x == typeof( ulong ) && attr is BlendIndices => ColorFormat.COLOR_FORMAT_R16G16B16A16_UINT,
				Type x when x == typeof( ulong ) && attr is BlendWeight => ColorFormat.COLOR_FORMAT_R16G16B16A16_UNORM,
				Type x when x == typeof( uint ) => ColorFormat.COLOR_FORMAT_R32_SINT,
				Type x when x == typeof( int ) => ColorFormat.COLOR_FORMAT_R32_UINT,
				Type x when x == typeof( char ) => ColorFormat.COLOR_FORMAT_R8_SINT,
				Type x when x == typeof( byte ) => ColorFormat.COLOR_FORMAT_R8_UINT,
				Type x when x == typeof( Color32 ) => attr is BlendIndices ? ColorFormat.COLOR_FORMAT_R8G8B8A8_UINT : ColorFormat.COLOR_FORMAT_R8G8B8A8_UNORM,

				// TODO - we might want to support enums?

				_ => throw new NotImplementedException( $"No case implemented for type {fieldType}" )
			};

			var index = attr.Index;

			// if it's not defined, do it using order
			// and hope to god that they stay in the right order when compiled!
			// if not we need to try to order them using the code line number like in TypeLibrary
			if ( index == -1 )
			{
				for ( int i = 0; i < 32; i++ )
				{
					var name = $"{attr.Semantic}{i}";
					if ( !slots.Contains( name ) )
					{
						index = i;
						break;
					}
				}
			}

			var str = $"{attr.Semantic}{index}";

			if ( slots.Contains( str ) )
				throw new NotImplementedException( $"Vertex struct '{t.FullName}' contains '{str}' multiple times" );

			//Log.Info( $"{t.FullName} {attr.Semantic} {index}" );

			described.Add( new Borealis.Source2.Models.VertexField( attr.Semantic, index, (Borealis.Source2.Models.ColorFormat)format, offset, 0, false, 0 ) );

			slots.Add( str );
			offset += size;
		}

		if ( packedBones != packedWeights )
			throw new ArgumentException( "Eight influences require both BlendIndices and BlendWeight to be ulong fields." );

		return [.. described];
	}



	/// <summary>
	/// Drop every cached layout so the next <see cref="FieldsOf(Type)"/> describes it again. Called on hotload,
	/// where a vertex struct's byte layout can change while its <see cref="Type"/> identity is preserved.
	/// </summary>
	internal static void FreeAll()
	{
		BorealisVulkanRenderBackend.ForgetVertexLayouts();
		fields.Clear();
	}

	[EditorBrowsable( EditorBrowsableState.Never )]
	public abstract class BaseAttribute : System.Attribute
	{
		internal int Index = -1;

		internal virtual string Semantic { get; }
	}

	public class Position : BaseAttribute
	{
		public Position() { }
		public Position( int index ) { Index = index; }
		internal override string Semantic => "position";
	}

	public class Normal : BaseAttribute
	{
		public Normal() { }
		public Normal( int index ) { Index = index; }
		internal override string Semantic => "normal";
	}

	public class Color : BaseAttribute
	{
		public Color() { }
		public Color( int index ) { Index = index; }
		internal override string Semantic => "color";
	}

	public class TexCoord : BaseAttribute
	{
		public TexCoord() { }
		public TexCoord( int index ) { Index = index; }
		internal override string Semantic => "texcoord";
	}

	public class Tangent : BaseAttribute
	{
		public Tangent() { }
		public Tangent( int index ) { Index = index; }
		internal override string Semantic => "tangent";
	}

	/// <summary>Four byte weights in a Color32 or eight in a ulong, least significant byte first. Weights must sum to 255.</summary>
	public class BlendWeight : BaseAttribute
	{
		public BlendWeight() { }
		public BlendWeight( int index ) { Index = index; }
		internal override string Semantic => "blendweight";
	}

	/// <summary>Four bone indices in a Color32 or eight in a ulong, in the same byte order as BlendWeight.</summary>
	public class BlendIndices : BaseAttribute
	{
		public BlendIndices() { }
		public BlendIndices( int index ) { Index = index; }
		internal override string Semantic => "blendindices";
	}

	/*
	 * 
		"binormal";
		"specular";
		"psize";
		"tessfactor";
		"positiont";
	*/
}
