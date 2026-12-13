using Sandbox.Animation;

namespace Sandbox.Mounting;

public abstract partial class Source2Mount
{
	sealed class ModelAsset( Content content, string file ) : ResourceLoader<Source2Mount>
	{
		Material ResolveMaterial( string path ) => Host.FindMaterial( RelativePath, path ) is { } uri ? Material.Load( uri ) : null;

		protected override object Load() => content.Read( file ) is { } bytes
			? VmdlImporter.Load( Path, bytes, content.ReadDependency, ResolveMaterial ) : null;

		LegacyAnimations animations;
		public LegacyAnimations Animations
		{
			get
			{
				lock ( this )
				{
					if ( content.IsDisposed ) return null;
					return animations ??= new LegacyAnimations( RelativePath, content.ReadDependency );
				}
			}
		}

		protected override void Shutdown()
		{
			lock ( this ) animations = null;
		}

		protected override ResourceLoader ResolveChild( string name, out ResourceType type )
		{
			type = default;
			if ( name.Equals( "skeleton.skel", StringComparison.OrdinalIgnoreCase ) )
			{
				if ( Animations?.HasSkeleton != true ) return null;
				type = ResourceType.AnimationSkeleton;
				return new SkeletonAsset();
			}

			if ( !name.EndsWith( ".anim", StringComparison.OrdinalIgnoreCase ) ) return null;
			var clip = name[..^5];
			if ( Animations?.Find( clip ) is null ) return null;
			type = ResourceType.AnimationClip;
			return new ClipAsset( clip );
		}
	}

	// Keep the decoded animation data on the parent so shutdown retires all its children together.
	sealed class SkeletonAsset : ResourceLoader
	{
		protected override object Load() => ((ModelAsset)Parent).Animations?.CreateSkeleton( Path );
	}

	sealed class ClipAsset( string name ) : ResourceLoader
	{
		protected override object Load()
		{
			if ( ((ModelAsset)Parent).Animations?.Find( name ) is not { } create ) return null;
			return Skeleton.Load( Parent.Path + "/skeleton.skel" ) is { IsError: false } skeleton ? create( skeleton, Path ) : null;
		}
	}
}
