extern alias formssample;

using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BifrostQL.Host.Test;

/// <summary>
/// examples/forms-sample, which no solution built, no longer compiled, linked to routes it did not
/// map and posted its forms to nowhere. These drive the sample as a browser does: every link on
/// its pages answers, and every form it serves can be submitted.
/// </summary>
public sealed class FormsSampleTests
{
    private static WebApplicationFactory<formssample::Program> Sample() => new();

    private static HttpClient Client(WebApplicationFactory<formssample::Program> sample)
        => sample.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Every_link_on_every_page_answers()
    {
        await using var sample = Sample();
        using var client = Client(sample);

        var pending = new Queue<string>(new[] { "/" });
        var seen = new HashSet<string> { "/" };
        var broken = new List<string>();
        while (pending.Count > 0)
        {
            var url = pending.Dequeue();
            using var response = await client.GetAsync(url);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                broken.Add($"{url} {(int)response.StatusCode}");
                continue;
            }
            if (response.Content.Headers.ContentType?.MediaType != "text/html")
                continue;
            var html = await response.Content.ReadAsStringAsync();
            foreach (Match link in Regex.Matches(html, "(?:href|src)=\"(/[^\"]*)\""))
            {
                var next = WebUtility.HtmlDecode(link.Groups[1].Value);
                if (seen.Add(next))
                    pending.Enqueue(next);
            }
        }

        broken.Should().BeEmpty();
        seen.Should().Contain(new[] { "/demo/new/Products", "/demo/edit/Products/1", "/demo/delete/Orders/1", "/demo/view/Customers/1", "/bifrost-forms.css" });
    }

    [Theory]
    [InlineData("/demo/insert/Products")]
    [InlineData("/demo/update/Products/1")]
    [InlineData("/demo/delete/Products/1")]
    [InlineData("/demo/delete/Orders/1")]
    [InlineData("/demo/view/Products/1")]
    public async Task The_documented_routes_answer(string url)
    {
        await using var sample = Sample();
        using var client = Client(sample);

        using var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_product_can_be_created_updated_and_deleted_through_its_forms()
    {
        await using var sample = Sample();
        using var client = Client(sample);

        var fields = new Dictionary<string, string>
        {
            ["Name"] = "Desk Lamp", ["Description"] = "LED", ["Price"] = "18.50", ["CategoryId"] = "1", ["Status"] = "draft",
        };
        using var created = await SubmitAsync(client, "/demo/new/Products", fields);
        created.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var list = await client.GetStringAsync("/demo/list/Products");
        list.Should().Contain("Desk Lamp");
        var id = Regex.Match(list, "/demo/view/Products/(\\d+)\">Desk Lamp<").Groups[1].Value;
        id.Should().NotBeEmpty();

        fields["Id"] = id;
        fields["Name"] = "Floor Lamp";
        fields["InStock"] = "true";
        using var updated = await SubmitAsync(client, $"/demo/edit/Products/{id}", fields);
        updated.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await client.GetStringAsync($"/demo/view/Products/{id}")).Should().Contain("Floor Lamp").And.Contain("18.50");

        using var deleted = await SubmitAsync(client, $"/demo/delete/Products/{id}",
            new Dictionary<string, string> { ["Id"] = id, ["confirm"] = "yes" });
        deleted.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await client.GetStringAsync("/demo/list/Products")).Should().NotContain("Floor Lamp");
    }

    [Fact]
    public async Task An_invalid_submission_shows_the_form_again_with_its_errors_and_stores_nothing()
    {
        await using var sample = Sample();
        using var client = Client(sample);

        using var response = await SubmitAsync(client, "/demo/new/Customers", new Dictionary<string, string>
        {
            ["Name"] = "Dana", ["Email"] = "not-an-address", ["Country"] = "US",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid email address").And.Contain("value=\"Dana\"");
        (await client.GetStringAsync("/demo/list/Customers")).Should().NotContain("Dana");
    }

    [Fact]
    public async Task A_submission_without_the_forms_token_is_refused()
    {
        await using var sample = Sample();
        using var client = Client(sample);

        using var body = new FormUrlEncodedContent(new Dictionary<string, string> { ["Id"] = "1", ["confirm"] = "yes" });
        using var response = await client.PostAsync("/demo/form/Products/delete/1", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetStringAsync("/demo/list/Products")).Should().Contain("Wireless Mouse");
    }

    [Fact]
    public async Task The_list_searches_and_sorts()
    {
        await using var sample = Sample();
        using var client = Client(sample);

        var found = await client.GetStringAsync("/demo/list/Products?search=hub");
        found.Should().Contain("USB-C Hub").And.NotContain("Wireless Mouse");

        var sorted = await client.GetStringAsync("/demo/list/Products?sort=Price&dir=desc");
        sorted.IndexOf("USB-C Hub", StringComparison.Ordinal).Should().BeLessThan(sorted.IndexOf("Cotton T-Shirt", StringComparison.Ordinal));
        sorted.IndexOf("Wireless Mouse", StringComparison.Ordinal).Should().BeLessThan(sorted.IndexOf("Cotton T-Shirt", StringComparison.Ordinal));
    }

    // Reads the page that holds the form, then posts the form it served, with the hidden token.
    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string page, IReadOnlyDictionary<string, string> fields)
    {
        var html = await client.GetStringAsync(page);
        var action = Regex.Match(html, "<form method=\"POST\" action=\"([^\"]+)\"").Groups[1].Value;
        action.Should().NotBeEmpty();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;

        using var body = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" } };
        foreach (var (name, value) in fields)
            body.Add(new StringContent(value), name);
        return await client.PostAsync(WebUtility.HtmlDecode(action), body);
    }
}
