using System.Net;
using System.Net.Http.Json;
using Allure.Net.Commons;
using Allure.NUnit;
using Microsoft.Playwright;
using NUnit.Framework;
using QaDotnetWorkflows.Tests.Database;
using QaDotnetWorkflows.Tests.Fixtures;
using QaDotnetWorkflows.Tests.Models;
using QaDotnetWorkflows.Tests.TestData;

namespace QaDotnetWorkflows.Tests.Workflows;

[TestFixture]
[AllureNUnit]
[Category("Ui")]
[Category("Workflow")]
public class TicketActionTests : UiTest
{
    [Test]
    public async Task StoredMarkupRemainsLiteralInTicketsAndCommentsAfterReload()
    {
        const string image = "<img src=x onerror=\"window.__ticketMarkupExecuted=true\">";
        const string description = "<svg onload=\"window.__ticketMarkupExecuted=true\"></svg>";
        var request = TicketData.NewTicket();
        request.Title = $"Ticket {Guid.NewGuid():N} {image}";
        request.Description = description;
        var ticket = await Data.CreateAsync(request);
        await Tickets.OpenAsync();
        await Expect(Tickets.TicketLink(ticket.Title)).ToBeVisibleAsync();
        await Expect(Page.Locator("#ticket-rows img")).ToHaveCountAsync(0);
        Assert.That(await Page.EvaluateAsync<bool>("() => window.__ticketMarkupExecuted === true"), Is.False);

        await Tickets.TicketLink(ticket.Title).ClickAsync();
        await Expect(Details.Heading).ToHaveTextAsync(ticket.Title);
        await Expect(Details.Description).ToHaveTextAsync(description);
        await Details.AddCommentAsync(image);
        await Expect(Details.Comments).ToHaveTextAsync(new[] { image });
        await Expect(Page.Locator("#detail-title img, #detail-description svg, #comments img")).ToHaveCountAsync(0);
        Assert.That(await Page.EvaluateAsync<bool>("() => window.__ticketMarkupExecuted === true"), Is.False);

        await Page.ReloadAsync();

        await Expect(Details.Heading).ToHaveTextAsync(ticket.Title);
        await Expect(Details.Description).ToHaveTextAsync(description);
        await Expect(Details.Comments).ToHaveTextAsync(new[] { image });
        await Expect(Page.Locator("#detail-title img, #detail-description svg, #comments img")).ToHaveCountAsync(0);
        Assert.That(await Page.EvaluateAsync<bool>("() => window.__ticketMarkupExecuted === true"), Is.False);
        using var response = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await response.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments.Select(comment => comment.Body), Is.EqualTo(new[] { image }));
    }

    [Test]
    public async Task PriorityChangedInUiIsReturnedByApi()
    {
        var request = TicketData.NewTicket("Low");
        var ticket = await Data.CreateAsync(request);
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Priority).ToHaveTextAsync("Low");

        await Details.EditAsync();
        request.Priority = "High";
        await Form.FillAsync(request);
        await Form.SaveAsync();
        await Expect(Details.Priority).ToHaveTextAsync("High");

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Priority, Is.EqualTo("High"));
            Assert.That(saved.Title, Is.EqualTo(ticket.Title));
            Assert.That(saved.Description, Is.EqualTo(ticket.Description));
            Assert.That(saved.Status, Is.EqualTo("Open"));
        }
    }

    [Test]
    [Category("Smoke")]
    public async Task StartingWorkUpdatesApiAndDatabase()
    {
        var ticket = await AllureApi.Step("Prepare an open ticket through API",
            () => Data.CreateAsync(TicketData.NewTicket()));

        await AllureApi.Step("Start work in the browser", async () =>
        {
            await Details.OpenAsync(ticket.Id);
            await Expect(Details.Status).ToHaveTextAsync("Open");
            await Details.StartWorkAsync();
            await Expect(Details.Status).ToHaveTextAsync("InProgress");
        });

        await AllureApi.Step("Verify the saved status through API and PostgreSQL", async () =>
        {
            using var response = await Api.GetAsync(ticket.Id);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
                ?? throw new AssertionException("Get response was empty.");
            Assert.That(saved.Status, Is.EqualTo("InProgress"));
            var database = new TicketDatabase(Settings.DatabaseConnection);
            Assert.That(await database.GetStatusAsync(ticket.Id), Is.EqualTo("InProgress"));
        });
    }

    [Test]
    public async Task ResolvingTicketPreservesTheUiCommentInApi()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var prepared = await Api.ChangeStatusAsync(ticket.Id, "InProgress");
        Assert.That(prepared.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Status).ToHaveTextAsync("InProgress");

        const string comment = "Delivery date confirmed with the customer.";
        await Details.AddCommentAsync(comment);
        await Expect(Details.Comments).ToHaveTextAsync(new[] { comment });
        await Details.ResolveAsync();
        await Expect(Details.Status).ToHaveTextAsync("Resolved");

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        Assert.That(saved.Status, Is.EqualTo("Resolved"));

        using var commentsResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments, Has.Count.EqualTo(1));
        Assert.That(comments[0].Id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(comments[0].Body, Is.EqualTo(comment));
    }

    [Test]
    public async Task CommentHeadingUpdatesAfterAddingComment()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (0)");

        await Details.AddCommentAsync("Waiting for the customer's reply.");

        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (1)");
    }

    [Test]
    public async Task CorrectedCommentClearsThePreviousValidationError()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Heading).ToHaveTextAsync(ticket.Title);

        await Details.AddCommentAsync("   ");
        var error = Page.GetByRole(AriaRole.Alert);
        await Expect(error).ToHaveTextAsync("Comment must contain 1 to 2000 characters.");
        await Expect(error).ToBeVisibleAsync();
        await Expect(Details.CommentInput).ToHaveValueAsync("   ");
        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (0)");

        const string comment = "Corrected investigation notes.";
        await Details.AddCommentAsync(comment);

        await Expect(Details.Comments).ToHaveTextAsync(new[] { comment });
        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (1)");
        await Expect(Details.CommentInput).ToHaveValueAsync("");
        await Expect(error).ToBeHiddenAsync();

        using var response = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(saved.Select(item => item.Body), Is.EqualTo(new[] { comment }));
    }

    [Test]
    public async Task SwitchingTicketsClearsThePreviousCommentDraft()
    {
        var first = await Data.CreateAsync(TicketData.NewTicket());
        var second = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(first.Id);
        await Expect(Details.Heading).ToHaveTextAsync(first.Title);
        await Details.CommentInput.FillAsync("Draft intended only for the first ticket.");

        await Details.BackToTicketsAsync();
        await Tickets.TicketLink(second.Title).ClickAsync();

        await Expect(Details.Heading).ToHaveTextAsync(second.Title);
        await Expect(Details.CommentInput).ToHaveValueAsync("");
        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (0)");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SlowPreviousDetailCannotReplaceTheLatestTicket(bool fails)
    {
        var first = await Data.CreateAsync(TicketData.NewTicket("Low"));
        var latest = await Data.CreateAsync(TicketData.NewTicket("High"));
        using var comment = await Api.AddCommentAsync(latest.Id, "Notes for the latest ticket.");
        Assert.That(comment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Tickets.OpenAsync();
        await Expect(Tickets.TicketLink(first.Title)).ToBeVisibleAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync($"**/api/tickets/{first.Id}", async route =>
        {
            var response = await route.FetchAsync();
            held.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (fails)
                await route.FulfillAsync(new() { Status = 503, ContentType = "application/json", Body = "{\"error\":\"Previous ticket failed.\"}" });
            else
                await route.FulfillAsync(new() { Response = response });
            delivered.TrySetResult();
        });
        try
        {
            await Tickets.TicketLink(first.Title).ClickAsync();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Tickets.TicketLink(latest.Title).ClickAsync();
            await Expect(Details.Heading).ToHaveTextAsync(latest.Title);
            const string draft = "Draft for the latest ticket.";
            await Details.CommentInput.FillAsync(draft);
            release.TrySetResult();
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

            await Expect(Page).ToHaveURLAsync($"{Settings.BaseUrl}/#tickets/{latest.Id}");
            await Expect(Details.Heading).ToHaveTextAsync(latest.Title);
            await Expect(Details.Priority).ToHaveTextAsync("High");
            await Expect(Details.Comments).ToHaveTextAsync(new[] { "Notes for the latest ticket." });
            await Expect(Details.CommentInput).ToHaveValueAsync(draft);
            await Expect(Page.GetByRole(AriaRole.Alert)).ToBeHiddenAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SlowPreviousCommentsCannotChangeTheLatestTicket(bool fails)
    {
        var first = await Data.CreateAsync(TicketData.NewTicket("Low"));
        var latest = await Data.CreateAsync(TicketData.NewTicket("High"));
        using var firstComment = await Api.AddCommentAsync(first.Id, "Previous ticket notes.");
        using var latestComment = await Api.AddCommentAsync(latest.Id, "Latest ticket notes.");
        Assert.That(firstComment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(latestComment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await Tickets.OpenAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync($"**/api/tickets/{first.Id}/comments", async route =>
        {
            var response = await route.FetchAsync();
            held.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (fails)
                await route.FulfillAsync(new() { Status = 503, ContentType = "application/json", Body = "{\"error\":\"Previous comments failed.\"}" });
            else
                await route.FulfillAsync(new() { Response = response });
            delivered.TrySetResult();
        });
        try
        {
            await Tickets.TicketLink(first.Title).ClickAsync();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Tickets.TicketLink(latest.Title).ClickAsync();
            await Expect(Details.Heading).ToHaveTextAsync(latest.Title);
            await Details.CommentInput.FillAsync("Current draft.");
            release.TrySetResult();
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

            await Expect(Details.Heading).ToHaveTextAsync(latest.Title);
            await Expect(Details.Comments).ToHaveTextAsync(new[] { "Latest ticket notes." });
            await Expect(Details.CommentInput).ToHaveValueAsync("Current draft.");
            await Expect(Page.GetByRole(AriaRole.Alert)).ToBeHiddenAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LatestTicketLoadingErrorRemainsVisible(bool comments)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Tickets.OpenAsync();
        var path = $"**/api/tickets/{ticket.Id}" + (comments ? "/comments" : "");
        await Page.RouteAsync(path, route => route.FulfillAsync(new()
        {
            Status = 503,
            ContentType = "application/json",
            Body = "{\"error\":\"Latest ticket request failed.\"}"
        }));

        await Tickets.TicketLink(ticket.Title).ClickAsync();

        await Expect(Page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Latest ticket request failed.");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task PendingStatusOrDetailRefreshCannotInterruptEditing(bool fails, bool pendingStatus)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket("Low"));
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Heading).ToBeVisibleAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = $"**/api/tickets/{ticket.Id}" + (pendingStatus ? "/status" : "");
        await Page.RouteAsync(path, async route =>
        {
            var response = await route.FetchAsync();
            held.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (fails)
                await route.FulfillAsync(new() { Status = 503, ContentType = "application/json", Body = "{\"error\":\"Previous refresh failed.\"}" });
            else
                await route.FulfillAsync(new() { Response = response });
            delivered.TrySetResult();
        });
        try
        {
            await Details.StartWorkAsync();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Details.EditAsync();
            await Form.Title.FillAsync("Unsaved editing draft.");
            release.TrySetResult();
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

            await Expect(Form.Title).ToBeVisibleAsync();
            await Expect(Form.Title).ToHaveValueAsync("Unsaved editing draft.");
            await Expect(Details.Heading).ToBeHiddenAsync();
            await Expect(Page.GetByRole(AriaRole.Alert)).ToBeHiddenAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CurrentStatusActionOrRefreshErrorRemainsVisible(bool refresh)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Heading).ToBeVisibleAsync();
        var path = $"**/api/tickets/{ticket.Id}" + (refresh ? "" : "/status");
        await Page.RouteAsync(path, route => route.FulfillAsync(new()
        {
            Status = 503,
            ContentType = "application/json",
            Body = "{\"error\":\"Current status operation failed.\"}"
        }));

        await Details.StartWorkAsync();

        await Expect(Page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Current status operation failed.");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Start work" })).ToBeEnabledAsync();
    }

    [Test]
    public async Task StartingWorkPreservesTheCurrentCommentDraft()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Heading).ToHaveTextAsync(ticket.Title);
        const string draft = "Investigation notes still being written.";
        await Details.CommentInput.FillAsync(draft);

        await Details.StartWorkAsync();

        await Expect(Details.Status).ToHaveTextAsync("InProgress");
        await Expect(Details.CommentInput).ToHaveValueAsync(draft);
        await Expect(Details.CommentsHeading).ToHaveTextAsync("Comments (0)");
    }

    [Test]
    public async Task AddedCommentShowsItsCreationTime()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);

        await Details.AddCommentAsync("Timestamp should be visible.");

        await Expect(Details.CommentTimes).ToHaveCountAsync(1);
        await Expect(Details.CommentTimes).ToBeVisibleAsync();
        var dateTime = await Details.CommentTimes.GetAttributeAsync("datetime");
        Assert.That(DateTimeOffset.TryParse(dateTime, out _), Is.True,
            $"Expected a valid DateTimeOffset, but received '{dateTime}'.");
    }

    [Test]
    public async Task TicketDetailsShowItsCreationTime()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());

        await Details.OpenAsync(ticket.Id);

        await Expect(Details.CreatedTime).ToBeVisibleAsync();
        var dateTime = await Details.CreatedTime.GetAttributeAsync("datetime");
        Assert.That(DateTimeOffset.TryParse(dateTime, out var displayed), Is.True,
            $"Expected a valid DateTimeOffset, but received '{dateTime}'.");
        Assert.That(displayed, Is.EqualTo(ticket.CreatedAt));
    }

    [Test]
    public async Task DeletedTicketDisappearsFromUiAndApi()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        await Details.OpenAsync(ticket.Id);
        await Expect(Details.Heading).ToHaveTextAsync(ticket.Title);

        await Details.DeleteAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Tickets", Exact = true })).ToBeVisibleAsync();
        await Expect(Tickets.TicketLink(ticket.Title)).ToHaveCountAsync(0);

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}
