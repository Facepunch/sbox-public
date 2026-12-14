using System.Threading;

namespace Sandbox;

internal static class ShaderServices
{
	internal static Func<Shader, Shader.ShaderSchema> ReadSchema = _ => new() { Variables = [], Combos = [] };
	internal static Func<bool> IsDedicatedServer = () => false;
	internal delegate Shader ResourceFinder( ref ResourceId id );
	internal static ResourceFinder FindResource = ( ref ResourceId _ ) => null;
	internal static Func<Borealis.Content.ContentFiles> Content = () => null;
	internal static Func<BaseFileSystem> FileSystem = () => null;
	internal static Func<string, CancellationToken, Task<Shader>> CompileAnonymous = ( _, _ ) => throw HostRequired();
	internal static Func<string, string, CancellationToken, Task<Shader>> CompileSource = ( _, _, _ ) => throw HostRequired();
	internal static Func<BaseFileSystem, string, CancellationToken, Task<Shader>> CompileFile = ( _, _, _ ) => throw HostRequired();

	static InvalidOperationException HostRequired() => new( "Shader compilation requires a configured shader compiler host." );
}
