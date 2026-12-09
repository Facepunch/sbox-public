namespace Sandbox;

/// <summary>
/// A <a href="https://en.wikipedia.org/wiki/Shader">shader</a> is a specialized and complex computer program that use
/// world geometry, materials and textures to render graphics.
/// </summary>
// The resource is managed: a path materials name, and what its compiled file says when something asks (read here, the
// renderer reads its own copy). Nothing native holds it.
public partial class Shader : Resource
{
	bool destroyed;

	public override bool IsValid => !destroyed;

	/// <summary>
	/// Compiled from a string with no name, nothing can find it by its path. Materials are given it directly.
	/// </summary>
	internal bool IsAnonymous { get; set; }

	/// <summary>The compiled file's bytes, for an anonymous shader, which has no file; null for every other.</summary>
	internal byte[] Compiled { get; init; }

	internal Shader( string name, Guid? guid = null )
	{
		RegisterWeakResourceId( name, guid );
	}

	internal override void Destroy()
	{
		if ( !destroyed )
		{
			destroyed = true;
			Forget( this );
		}

		base.Destroy();
	}

	/// <summary>The path of the shader's source as materials name it (<c>shaders/complex.shader</c>).</summary>
	internal string SourcePath => ResourcePath;
}
