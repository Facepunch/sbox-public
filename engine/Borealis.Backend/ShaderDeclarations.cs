using System.Runtime.CompilerServices;
using Borealis.Source2.Shaders;

namespace Borealis.Backend;

/// <summary>
/// Reads boolean shader attributes without a material. Checks the forward mode (or first available mode) with
/// default features, then falls back to module declarations.
/// </summary>
public static class ShaderDeclarations
{
	/// <summary>
	/// Marks effects that sample sun shadows away from visible surfaces, such as volumetric fog. Their shadow views
	/// retain all casters because the depth buffer does not bound the receivers.
	/// </summary>
	public const string ReadsSunShadowsOffSurfaces = "ReadsSunShadowsOffSurfaces";

	static readonly ConditionalWeakTable<ShaderFile, StrongBox<bool>> readsSunShadows = new();

	/// <summary>Returns the cached shadow declaration for a shader. Safe on any thread.</summary>
	public static bool ReadsSunShadows( ShaderFile shader )
		=> shader is not null && readsSunShadows.GetValue( shader, static s => new StrongBox<bool>( Declares( s, ReadsSunShadowsOffSurfaces ) ) ).Value;

	/// <summary>Whether <paramref name="shader"/> declares the bool attribute <paramref name="name"/> true.</summary>
	public static bool Declares( ShaderFile shader, string name ) => Compiled( shader, name ) ?? shader.ModuleAttribute( name ) ?? false;

	static bool? Compiled( ShaderFile shader, string name )
	{
		if ( shader.ModuleOnly ) return null;
		var mode = shader.Mode( "Forward" ) ?? shader.Mode( "VrForward" ) ?? (shader.Modes.Count > 0 ? shader.Modes[0] : null);
		if ( mode is null ) return null;

		foreach ( var type in (ReadOnlySpan<ShaderProgramType>)[ShaderProgramType.Features, ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute] )
		{
			if ( shader[type] is not { } program ) continue;
			var id = shader.StaticComboId( program, mode, ReadOnlySpan<int>.Empty );
			if ( !program.HasCombo( id ) ) continue;

			StaticCombo combo;
			try
			{
				combo = program.LoadCombo( id );
			}
			catch ( System.IO.InvalidDataException )
			{
				continue;
			}

			foreach ( var attribute in combo.Attributes )
			{
				if ( attribute.Value is bool value && string.Equals( attribute.Name, name, StringComparison.OrdinalIgnoreCase ) ) return value;
			}
		}

		return null;
	}
}
