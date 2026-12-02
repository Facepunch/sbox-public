using System.ComponentModel;

namespace Sandbox.Internal;

/// <summary>
/// What a Slang surface's generated class (Sandbox.Generator's SurfaceClassWriter) reads its properties through: a field's
/// value as Borealis fills it (what code set for the field under any of its names, then the material's file), or the
/// field's default where neither has one, as the material draws. Not for game code to call.
/// </summary>
[EditorBrowsable( EditorBrowsableState.Never )]
public static class SurfaceValues
{
	/// <summary>The field <paramref name="name"/>'s value on <paramref name="material"/>, or <paramref name="fallback"/> (its default) where it has none.</summary>
	public static Vector4 Vector( Material material, string name, Vector4 fallback ) => material is not null && material.TryValue( name, out var value ) ? value : fallback;

	/// <summary>An int, uint or bool field's value (a uint as its bits), exact where code set an int, or <paramref name="fallback"/> where it has none.</summary>
	public static int Int( Material material, string name, int fallback ) => material is not null && material.TryInt( name, out var value ) ? value : fallback;
}
