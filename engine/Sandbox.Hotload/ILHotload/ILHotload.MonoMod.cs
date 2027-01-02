using MonoMod.Core;
using MonoMod.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Sandbox;

public partial class ILHotload
{
	// MonoMod has no public cache invalidation API. Both declaring types are static classes.
	private const string ReflectionHelperType = "MonoMod.Utils.ReflectionHelper, MonoMod.Utils";
	private const string ExtensionsType = "MonoMod.Utils.Extensions, MonoMod.Utils";

	[UnsafeAccessor( UnsafeAccessorKind.StaticField )]
	private static extern ref readonly Dictionary<string, WeakReference> AssemblyCache( [UnsafeAccessorType( ReflectionHelperType )] object _ = null );

	[UnsafeAccessor( UnsafeAccessorKind.StaticField )]
	private static extern ref readonly Dictionary<string, WeakReference[]> AssembliesCache( [UnsafeAccessorType( ReflectionHelperType )] object _ = null );

	[UnsafeAccessor( UnsafeAccessorKind.StaticField )]
	private static extern ref readonly Dictionary<string, WeakReference> ResolveReflectionCache( [UnsafeAccessorType( ReflectionHelperType )] object _ = null );

	[UnsafeAccessor( UnsafeAccessorKind.StaticField, Name = "_GetManagedSizeCache" )]
	private static extern ref readonly ConcurrentDictionary<Type, int> ManagedSizes( [UnsafeAccessorType( ExtensionsType )] object _ = null );

	private static void ReplaceMonoModReflectionCache( Assembly assembly )
	{
		// Reflection lookups by name can find the previous build of the same assembly.
		var cache = AssemblyCache();
		cache.Clear();
		AssembliesCache().Clear();
		ResolveReflectionCache().Clear();
		cache[assembly.GetRuntimeHashedFullName()] = new WeakReference( assembly );
	}

	private ICoreDetour CreateDetour( MethodBase source, MethodInfo target )
	{
		if ( source is not MethodInfo { ReturnType: { IsCollectible: true } type } )
			return DetourFactory.CreateDetour( source, target );

		// Resolve the cache before patching so a change in MonoMod can fall back to a full hotload.
		var sizes = ManagedSizes();
		try
		{
			return DetourFactory.CreateDetour( source, target );
		}
		finally
		{
			// MonoMod caches the size of the return type. Even a tuple can root a package through a type argument.
			sizes.TryRemove( type, out _ );

			// The runtime async calling convention can also size T directly.
			if ( type.IsConstructedGenericType )
			{
				var definition = type.GetGenericTypeDefinition();
				if ( definition == typeof( Task<> ) || definition == typeof( ValueTask<> ) )
					sizes.TryRemove( type.GenericTypeArguments[0], out _ );
			}
		}
	}
}
