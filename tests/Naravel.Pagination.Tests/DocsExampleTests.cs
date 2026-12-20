using Naravel.Pagination;

namespace Naravel.Pagination.Tests;

public sealed class DocsExampleTests
{
    [Fact]
    public void The_quickstart_page_shape_and_links_match_the_package_contract()
    {
        var page = new Paginated<string>(["Ada", "Grace"], total: 25, currentPage: 1, perPage: 2)
            .WithPath("/people");

        page.Items.Should().Equal("Ada", "Grace");
        page.Total.Should().Be(25);
        page.CurrentPage.Should().Be(1);
        page.PerPage.Should().Be(2);
        page.LastPage.Should().Be(13);
        page.Links.First.Should().Be("/people?page=1");
    }
}
