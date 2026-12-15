using Sandbox.Mounting;

namespace Sandbox;

public partial class Model
{
	/// <summary>
	/// Load a model by file path.
	/// </summary>
	/// <param name="filename">The file path to load as a model.</param>
	/// <returns>The loaded model, or null</returns>
	public static Model Load( string filename ) => Load( (ResourceId)filename );

	internal static Model Load( ResourceId id )
	{
		if ( Application.IsShuttingDown )
			return null;

		ThreadSafe.AssertIsMainThread();

		if ( Game.Resources.TryGetNative<Model>( ref id, out var cached ) )
			return cached;

		// Outside the editor a reference with a path loads that path; its GUID only names a resource already known by it
		if ( id.Guid is Guid guid && !id.IsPathAuthoritative )
		{
			var native = NativeGlue.Resources.GetModel( id.Path, guid );
			return FromNative( native,
				name: native.IsError() ? id.Path : null ); // only use the (possibly stale) path if it failed to load, as feedback
		}

		if ( !string.IsNullOrWhiteSpace( id.Path ) )
		{
			id.Path = id.Path?.Replace( ".vmdl_c", ".vmdl" );

			if ( Sandbox.Mounting.Directory.TryLoad( id.Path, out object model ) && model is Model m )
				return m;

			if ( Game.Resources.TryGet<Model>( id.Path, out var resource ) )
				return resource;

			return FromNative( NativeGlue.Resources.GetModel( id.Path, Guid.Empty ), name: id.Path );
		}

		return Error;
	}

	/// <summary>
	/// Load a model by file path, without blocking while it loads.
	/// </summary>
	/// <param name="filename">The file path to load as a model.</param>
	/// <returns>The loaded model, or the error model</returns>
	public static async Task<Model> LoadAsync( string filename )
	{
		if ( Application.IsShuttingDown )
			return null;

		ThreadSafe.AssertIsMainThread();

		if ( string.IsNullOrWhiteSpace( filename ) )
			return Error;

		filename = filename.Replace( ".vmdl_c", ".vmdl" );

		if ( MountUtility.IsMountPath( filename ) )
			return await Sandbox.Mounting.Directory.TryLoadAsync( filename ) as Model ?? Error;

		if ( Game.Resources.TryGet<Model>( filename, out var resource ) )
			return resource;

		using var manifest = AsyncResourceLoader.Load( filename );
		if ( manifest is not null )
		{
			await manifest.WaitForLoad();
		}

		if ( Application.IsShuttingDown )
			return null;

		// The manifest loaded it, so this returns straight away unless the load failed
		return FromNative( NativeGlue.Resources.GetModel( filename, Guid.Empty ), name: filename );
	}
}
