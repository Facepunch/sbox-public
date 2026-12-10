using Refit;

namespace Sandbox.Services;

public partial class ServiceApi
{
	public interface INewsApi
	{
		[Get( "/news/platform" )]
		Task<NewsPostDto[]> GetPlatformNews( int take, int skip );
	}
}
