using Sandbox.Utility;

namespace Sandbox;

/// <summary>
/// A material. Uses several <see cref="Texture"/>s and a <see cref="Shader"/> with specific settings for more interesting visual effects.
/// </summary>
public sealed partial class Material : Resource
{
	internal IMaterialBacking Backing;
	bool managed;

	public override bool IsValid => managed || Backing?.IsValid == true;

	/// <summary>A shader and attributes drawn directly by Borealis, with no Source 2 material.</summary>
	internal static Material CreateManaged( string shader, string name = null ) => new( shader, name );

	private Material( string shader, string name )
	{
		managed = true;
		Name = name ?? shader;
		MadeFromShader = shader;
		IsRuntime = true;
		Attributes = RenderAttributes.CreateManaged();
		RegisterWeakResourceId( Name, Guid.NewGuid() );
	}

	/// <summary>
	/// Name (or path) of the material.
	/// </summary>
	public string Name { get; internal set; }

	/// <summary>
	/// Access to all of the attributes of this material.
	/// </summary>
	public RenderAttributes Attributes { get; internal set; }

	/// <summary>
	/// Made with <see cref="Create(string, string, bool)"/> or <see cref="CreateCopy"/> rather than loaded, so a
	/// reference to it can't be saved and loaded again.
	/// </summary>
	internal bool IsRuntime { get; private set; }

	/// <summary>
	/// Private constructor, use the material resource loader
	/// </summary>
	/// <param name="backing"></param>
	/// <param name="name"></param>
	/// <exception cref="System.Exception"></exception>
	internal Material( IMaterialBacking backing, string name )
	{
		ArgumentNullException.ThrowIfNull( backing );

		Backing = backing;
		this.Name = name;

		RegisterWeakResourceId( name, backing.GetGuid() );

		Attributes = new RenderAttributes( backing.GetRenderAttributes() );

		// Borealis.Vulkan lowers attributes itself: it draws with a managed copy (a post process blits with its material's
		// attributes: Unicycle Frenzy's speed lines)
		Attributes.KeepManagedCopy();
	}

	internal override void Destroy()
	{
		if ( managed ) Attributes?.Clear();
		managed = false;
		// kill the native pointer - it does with the native material
		// we want to reduce the risk that someone is holding on to it.
		Attributes?.SetBacking( null );
		Attributes = null;

		if ( Backing is { } backing )
		{
			Backing = null;
			backing.Dispose();
		}

		base.Destroy();
	}

	/// <summary>
	/// Create a copy of this material
	/// </summary>
	public Material CreateCopy( string name = null )
	{
		var copy = managed ? CreateManaged( MadeFromShader, name ?? Name ) : MaterialServices.CloneNative( this, name );
		if ( managed )
		{
			copy.Name = name ?? Name;
			Attributes.MergeTo( copy.Attributes );
		}
		if ( copy is not null )
		{
			copy.anonymousShader = anonymousShader;
			copy.IsRuntime = true;
			copy.IsCopy = true;
			copy.FilePath = FilePath;
			copy.MadeFromShader = MadeFromShader;
			copy.ShaderSetInCode = ShaderSetInCode;
			copy.SetInCode = CopySetInCode( SetInCode );
			copy.FeaturesSetInCode = FeaturesSetInCode;
			copy.SetInCodeVersion = SetInCodeVersion;
		}

		return copy;
	}

	/// <summary>
	/// Made by <see cref="CreateCopy"/>: nothing shares it unless handed on, so what made it can free it (<see cref="ReleaseCopy"/>).
	/// </summary>
	internal bool IsCopy { get; private set; }

	/// <summary>The compiled file this material reads, a copy's being its original's.</summary>
	internal string FilePath
	{
		get => filePath ?? ResourcePath;
		private set => filePath = value;
	}

	string filePath;

	/// <summary>
	/// Set a value on the loaded file this material reads, as every draw of the file reads it
	/// (<c>BackendDevice.SetValueOnLoadedMaterial</c>): the material editor's live edit, before the file holds it. Copies made
	/// for values set in code don't take it. False when the file isn't loaded.
	/// </summary>
	internal bool SetOnFile( string name, Vector4 value )
		=> MaterialServices.SetValueOnFile( FilePath, name, value );

	/// <summary><see cref="SetOnFile(string, Vector4)"/> for an int, exactly into a surface's int field.</summary>
	internal bool SetOnFile( string name, int value )
		=> MaterialServices.SetIntOnFile( FilePath, name, value );

	/// <summary>
	/// <see cref="SetOnFile(string, Vector4)"/> for features: every draw of the loaded file takes <paramref name="features"/>
	/// over the file's own, its pipelines made in the background. False when the file isn't loaded.
	/// </summary>
	internal bool SetFeaturesOnFile( IReadOnlyDictionary<string, int> features )
		=> MaterialServices.SetFeaturesOnFile( FilePath, features );

	/// <summary>
	/// The material at <paramref name="path"/> draws <paramref name="data"/> (its compiled <c>DATA</c> block) in place of its
	/// file from its next reload: an in-memory compile of unsaved edits. Null data, or <see cref="ClearReplacedFile"/>, puts
	/// the file back.
	/// </summary>
	internal static void ReplaceFile( string path, byte[] data )
		=> MaterialServices.ReplaceFile( path, data );

	/// <summary>The material at <paramref name="path"/> reads its file again from its next reload.</summary>
	internal static void ClearReplacedFile( string path )
		=> MaterialServices.ClearReplacedFile( path );

	/// <summary>
	/// A texture file compiled again under the same name (a generated texture whose image's settings changed): read it again
	/// where it's loaded, and reload the materials drawing it. For the material editor.
	/// </summary>
	internal static void ReloadTextureFile( string path )
		=> MaterialServices.ReloadTextureFile( path );

	/// <summary>
	/// The shader a material made in code has (<see cref="Create(string, string, bool)"/>), with no file of its own; null for one
	/// read from a file.
	/// </summary>
	internal string MadeFromShader { get; private set; }

	bool releaseQueued;

	/// <summary>
	/// Free a copy made by <see cref="CreateCopy"/> now, rather than when the garbage collector finalizes it. It goes at the
	/// end of this frame, after everything has rendered, so draws this frame may still use it; nothing should draw with it
	/// after that (delete its scene object, or give it another material). Does nothing for a material that isn't a copy, such
	/// as one from <see cref="Load(string)"/>, which others share.
	/// </summary>
	public void ReleaseCopy()
	{
		if ( !IsCopy || releaseQueued || !IsValid ) return;

		releaseQueued = true;

		// Frame end disposes it
#pragma warning disable CA2000 // Dispose objects before losing scope
		MaterialServices.DisposeAtFrameEnd( DisposeAction.Create( Destroy ) );
#pragma warning restore CA2000
	}
}
