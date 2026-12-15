using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Allure.NUnit;
using NUnit.Framework;
using QaDotnetWorkflows.Tests.Database;
using QaDotnetWorkflows.Tests.Fixtures;
using QaDotnetWorkflows.Tests.Models;
using QaDotnetWorkflows.Tests.TestData;

namespace QaDotnetWorkflows.Tests.Api;

[TestFixture]
[AllureNUnit]
[Category("Api")]
public class TicketApiTests : ApiTest
{
    public static IEnumerable<TestCaseData> InvalidTickets()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "invalid-tickets.json");
        var cases = JsonSerializer.Deserialize<List<InvalidTicketCase>>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("Invalid ticket cases were empty.");
        var tests = new List<TestCaseData>();
        foreach (var testCase in cases)
        {
            tests.Add(new TestCaseData(testCase).SetName(testCase.Name));
        }
        return tests;
    }

    [Test]
    [Category("Smoke")]
    public async Task CreatedTicketCanBeReadBack()
    {
        var request = TicketData.NewTicket("High");
        using var created = await Api.CreateAsync(request);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var ticket = await created.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Create response was empty.");
        Data.Track(ticket.Id);
        Assert.That(ticket.Id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(created.Headers.Location?.OriginalString, Is.EqualTo($"/api/tickets/{ticket.Id}"));

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(ticket.Id));
            Assert.That(saved.Title, Is.EqualTo(request.Title));
            Assert.That(saved.Description, Is.EqualTo(request.Description));
            Assert.That(saved.Priority, Is.EqualTo("High"));
            Assert.That(saved.Status, Is.EqualTo("Open"));
        }
    }

    [TestCase("Open", "InProgress")]
    [TestCase("InProgress", "Resolved")]
    public async Task ConcurrentEditingAndStatusChangePreserveBothResults(string initialStatus, string nextStatus)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket("Low"));
        if (initialStatus == "InProgress")
        {
            using var started = await Api.ChangeStatusAsync(ticket.Id, initialStatus);
            Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        using var commentResponse = await Api.AddCommentAsync(ticket.Id, "Discussion must survive concurrent changes.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Comment response was empty.");
        var update = TicketData.NewTicket("High");
        update.Title = $"  {update.Title}  ";
        update.Description = $"  {update.Description}  ";

        var editTask = Api.UpdateAsync(ticket.Id, update);
        var statusTask = Api.ChangeStatusAsync(ticket.Id, nextStatus);
        using var edited = await editTask;
        using var changed = await statusTask;
        Assert.That(edited.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Ticket response was empty.");
        using var commentsResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(ticket.Id));
            Assert.That(saved.Title, Is.EqualTo(update.Title.Trim()));
            Assert.That(saved.Description, Is.EqualTo(update.Description.Trim()));
            Assert.That(saved.Priority, Is.EqualTo("High"));
            Assert.That(saved.Status, Is.EqualTo(nextStatus));
            Assert.That(saved.CreatedAt, Is.EqualTo(ticket.CreatedAt));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
            Assert.That(comments.Select(item => (item.Id, item.Body, item.CreatedAt)),
                Is.EqualTo(new[] { (comment.Id, comment.Body, comment.CreatedAt) }));
        }
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.GetStatusAsync(ticket.Id), Is.EqualTo(nextStatus));
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.EqualTo(1));
    }

    [TestCase(1, 0, "Low")]
    [TestCase(120, 2000, "High")]
    public async Task TicketLengthBoundariesAreAcceptedAndPersisted(int titleLength, int descriptionLength, string priority)
    {
        var title = new string('t', titleLength);
        var description = new string('d', descriptionLength);
        var request = new CreateTicketRequest
        {
            Title = $" \t{title}\r\n ",
            Description = description,
            Priority = priority
        };
        using var response = await Api.CreateAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var created = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Create response was empty.");
        Data.Track(created.Id);
        using var savedResponse = await Api.GetAsync(created.Id);
        Assert.That(savedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await savedResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo($"/api/tickets/{created.Id}"));
            Assert.That(saved.Id, Is.EqualTo(created.Id));
            foreach (var ticket in new[] { created, saved })
            {
                Assert.That(ticket.Title, Is.EqualTo(title));
                Assert.That(ticket.Description, Is.EqualTo(description));
                Assert.That(ticket.Priority, Is.EqualTo(priority));
                Assert.That(ticket.Status, Is.EqualTo("Open"));
                Assert.That(ticket.CommentCount, Is.Zero);
            }
        }
    }

    [Test]
    public async Task TicketCreationTimeIsConsistentAcrossResponses()
    {
        using var createdResponse = await Api.CreateAsync(TicketData.NewTicket());
        Assert.That(createdResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var created = await createdResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Create response was empty.");
        Data.Track(created.Id);

        using var getResponse = await Api.GetAsync(created.Id);
        Assert.That(getResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await getResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.CreatedAt, Is.Not.EqualTo(default(DateTimeOffset)));
            Assert.That(saved.CreatedAt, Is.EqualTo(created.CreatedAt));
        }
    }

    [TestCaseSource(nameof(InvalidTickets))]
    public async Task InvalidTicketIsRejected(InvalidTicketCase testCase)
    {
        var request = new CreateTicketRequest
        {
            Title = testCase.Title,
            Description = $"Invalid ticket {Guid.NewGuid():N}",
            Priority = testCase.Priority
        };
        using var response = await Api.CreateAsync(request);
        if (response.IsSuccessStatusCode)
        {
            var unexpected = await response.Content.ReadFromJsonAsync<TicketResponse>();
            if (unexpected is not null)
            {
                Data.Track(unexpected.Id);
            }
        }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("errors").GetProperty(testCase.ErrorField)[0].GetString(),
            Is.EqualTo(testCase.ErrorMessage));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.CountByDescriptionAsync(request.Description), Is.Zero);
    }

    [TestCase("title", "Title must contain 1 to 120 characters.")]
    [TestCase("description", "Description must contain at most 2000 characters.")]
    [TestCase("priority", "Priority must be Low, Normal or High.")]
    public async Task NullTicketFieldIsRejectedWithoutInsertingARow(string field, string message)
    {
        var marker = $"Null field {Guid.NewGuid():N}";
        var request = new CreateTicketRequest { Title = marker, Description = marker, Priority = "Normal" };
        switch (field)
        {
            case "title": request.Title = null!; break;
            case "description": request.Description = null!; break;
            case "priority": request.Priority = null!; break;
        }
        using var response = await Api.CreateAsync(request);
        if (response.IsSuccessStatusCode)
        {
            var unexpected = await response.Content.ReadFromJsonAsync<TicketResponse>();
            if (unexpected is not null)
            {
                Data.Track(unexpected.Id);
            }
        }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("errors").GetProperty(field)[0].GetString(), Is.EqualTo(message));
        using var listResponse = await Api.ListAsync(marker, "", "");
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await listResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");
        Assert.That(matches, Is.Empty);
        var database = new TicketDatabase(Settings.DatabaseConnection);
        var count = field == "title"
            ? await database.CountByDescriptionAsync(marker)
            : await database.CountByTitleAsync(marker);
        Assert.That(count, Is.Zero);
    }

    [TestCase(121, 100, "title", "Title must contain 1 to 120 characters.")]
    [TestCase(100, 2001, "description", "Description must contain at most 2000 characters.")]
    public async Task OversizedTicketIsRejectedWithoutInsertingARow(
        int titleLength, int descriptionLength, string field, string message)
    {
        var marker = Guid.NewGuid().ToString("N");
        var request = new CreateTicketRequest
        {
            Title = marker.PadRight(titleLength, 't'),
            Description = marker.PadRight(descriptionLength, 'd'),
            Priority = "Normal"
        };
        using var response = await Api.CreateAsync(request);
        if (response.IsSuccessStatusCode)
        {
            var unexpected = await response.Content.ReadFromJsonAsync<TicketResponse>();
            if (unexpected is not null)
            {
                Data.Track(unexpected.Id);
            }
        }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("errors").GetProperty(field)[0].GetString(), Is.EqualTo(message));
        using var listResponse = await Api.ListAsync(marker, "", "");
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await listResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");
        Assert.That(matches, Is.Empty);
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.CountByDescriptionAsync(request.Description), Is.Zero);
    }

    [Test]
    public async Task UpdatingTicketPreservesItsWorkflowAndDiscussion()
    {
        var original = await Data.CreateAsync(TicketData.NewTicket("Low"));
        using var started = await Api.ChangeStatusAsync(original.Id, "InProgress");
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var commentResponse = await Api.AddCommentAsync(original.Id, "Existing investigation notes.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Create comment response was empty.");

        var update = TicketData.NewTicket("High");
        update.Title = $"  {update.Title}  ";
        update.Description = $"  {update.Description}  ";
        using var response = await Api.UpdateAsync(original.Id, update);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var updated = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Update response was empty.");

        using var savedResponse = await Api.GetAsync(original.Id);
        Assert.That(savedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await savedResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using (Assert.EnterMultipleScope())
        {
            foreach (var ticket in new[] { updated, saved })
            {
                Assert.That(ticket.Id, Is.EqualTo(original.Id));
                Assert.That(ticket.Title, Is.EqualTo(update.Title.Trim()));
                Assert.That(ticket.Description, Is.EqualTo(update.Description.Trim()));
                Assert.That(ticket.Priority, Is.EqualTo("High"));
                Assert.That(ticket.Status, Is.EqualTo("InProgress"));
                Assert.That(ticket.CreatedAt, Is.EqualTo(original.CreatedAt));
                Assert.That(ticket.CommentCount, Is.EqualTo(1));
            }
        }

        using var commentsResponse = await Api.GetCommentsAsync(original.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(comments[0].Id, Is.EqualTo(comment.Id));
            Assert.That(comments[0].Body, Is.EqualTo(comment.Body));
            Assert.That(comments[0].CreatedAt, Is.EqualTo(comment.CreatedAt));
        }
    }

    [TestCase(1, 0, "Low")]
    [TestCase(120, 2000, "High")]
    public async Task UpdatingResolvedTicketAcceptsLengthBoundariesWithoutReopeningIt(
        int titleLength, int descriptionLength, string priority)
    {
        var original = await Data.CreateAsync(TicketData.NewTicket());
        using var started = await Api.ChangeStatusAsync(original.Id, "InProgress");
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var resolved = await Api.ChangeStatusAsync(original.Id, "Resolved");
        Assert.That(resolved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var commentResponse = await Api.AddCommentAsync(original.Id, "Resolution details.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Comment response was empty.");
        var title = new string('t', titleLength);
        var description = new string('d', descriptionLength);
        var update = new CreateTicketRequest
        {
            Title = $" \t{title}\r\n ",
            Description = description,
            Priority = priority
        };

        using var response = await Api.UpdateAsync(original.Id, update);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var updated = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Update response was empty.");
        using var savedResponse = await Api.GetAsync(original.Id);
        Assert.That(savedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await savedResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using var commentsResponse = await Api.GetCommentsAsync(original.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        using (Assert.EnterMultipleScope())
        {
            foreach (var ticket in new[] { updated, saved })
            {
                Assert.That(ticket.Id, Is.EqualTo(original.Id));
                Assert.That(ticket.Title, Is.EqualTo(title));
                Assert.That(ticket.Description, Is.EqualTo(description));
                Assert.That(ticket.Priority, Is.EqualTo(priority));
                Assert.That(ticket.Status, Is.EqualTo("Resolved"));
                Assert.That(ticket.CreatedAt, Is.EqualTo(original.CreatedAt));
                Assert.That(ticket.CommentCount, Is.EqualTo(1));
            }
            Assert.That(comments.Select(item => (item.Id, item.Body, item.CreatedAt)),
                Is.EqualTo(new[] { (comment.Id, comment.Body, comment.CreatedAt) }));
        }
    }

    [TestCase("title", "Title must contain 1 to 120 characters.", false)]
    [TestCase("description", "Description must contain at most 2000 characters.", false)]
    [TestCase("priority", "Priority must be Low, Normal or High.", false)]
    [TestCase("title", "Title must contain 1 to 120 characters.", true)]
    [TestCase("description", "Description must contain at most 2000 characters.", true)]
    [TestCase("priority", "Priority must be Low, Normal or High.", true)]
    public async Task InvalidUpdatePreservesTheSavedTicket(string field, string message, bool nullValue)
    {
        var original = await Data.CreateAsync(TicketData.NewTicket("Low"));
        using var started = await Api.ChangeStatusAsync(original.Id, "InProgress");
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var commentResponse = await Api.AddCommentAsync(original.Id, "Existing investigation must survive invalid edits.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Comment response was empty.");
        var update = TicketData.NewTicket("High");
        switch (field)
        {
            case "title":
                update.Title = nullValue ? null! : new string('x', 121);
                break;
            case "description":
                update.Description = nullValue ? null! : new string('x', 2001);
                break;
            case "priority":
                update.Priority = nullValue ? null! : "Urgent";
                break;
        }

        using var response = await Api.UpdateAsync(original.Id, update);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("errors").GetProperty(field)[0].GetString(),
            Is.EqualTo(message));

        using var savedResponse = await Api.GetAsync(original.Id);
        Assert.That(savedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await savedResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(original.Id));
            Assert.That(saved.Title, Is.EqualTo(original.Title));
            Assert.That(saved.Description, Is.EqualTo(original.Description));
            Assert.That(saved.Priority, Is.EqualTo(original.Priority));
            Assert.That(saved.Status, Is.EqualTo("InProgress"));
            Assert.That(saved.CreatedAt, Is.EqualTo(original.CreatedAt));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
        }
        using var commentsResponse = await Api.GetCommentsAsync(original.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments.Select(item => (item.Id, item.Body, item.CreatedAt)),
            Is.EqualTo(new[] { (comment.Id, comment.Body, comment.CreatedAt) }));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.GetStatusAsync(original.Id), Is.EqualTo("InProgress"));
        Assert.That(await database.CountCommentsAsync(original.Id), Is.EqualTo(1));
    }

    [Test]
    public async Task UpdatingDeletedTicketDoesNotRecreateIt()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var deleted = await Api.DeleteAsync(ticket.Id);
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        var edit = TicketData.NewTicket("High");
        edit.Description = $"Edit after deletion {Guid.NewGuid():N}";
        using var response = await Api.UpdateAsync(ticket.Id, edit);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("error").GetString(), Is.EqualTo("Ticket not found."));

        using var saved = await Api.GetAsync(ticket.Id);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.GetStatusAsync(ticket.Id), Is.Null);
        Assert.That(await database.CountByDescriptionAsync(edit.Description), Is.Zero);
    }

    [Test]
    public async Task ChangingDeletedTicketStatusDoesNotRecreateItOrAffectOtherTickets()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        var other = await Data.CreateAsync(TicketData.NewTicket("High"));
        using var removedComment = await Api.AddCommentAsync(ticket.Id, "Discussion to remove.");
        using var retainedComment = await Api.AddCommentAsync(other.Id, "Discussion to retain.");
        Assert.That(removedComment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(retainedComment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var deleted = await Api.DeleteAsync(ticket.Id);
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        using var response = await Api.ChangeStatusAsync(ticket.Id, "InProgress");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("error").GetString(), Is.EqualTo("Ticket not found."));
        using var missing = await Api.GetAsync(ticket.Id);
        using var missingComments = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missingComments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        using var otherResponse = await Api.GetAsync(other.Id);
        Assert.That(otherResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await otherResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Other ticket response was empty.");
        using var commentsResponse = await Api.GetCommentsAsync(other.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Other comments response was empty.");
        var database = new TicketDatabase(Settings.DatabaseConnection);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(other.Id));
            Assert.That(saved.Title, Is.EqualTo(other.Title));
            Assert.That(saved.Description, Is.EqualTo(other.Description));
            Assert.That(saved.Priority, Is.EqualTo(other.Priority));
            Assert.That(saved.Status, Is.EqualTo(other.Status));
            Assert.That(saved.CreatedAt, Is.EqualTo(other.CreatedAt));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
            Assert.That(comments.Select(comment => comment.Body), Is.EqualTo(new[] { "Discussion to retain." }));
            Assert.That(await database.GetStatusAsync(ticket.Id), Is.Null);
            Assert.That(await database.CountCommentsAsync(ticket.Id), Is.Zero);
            Assert.That(await database.GetStatusAsync(other.Id), Is.EqualTo(other.Status));
            Assert.That(await database.CountCommentsAsync(other.Id), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task UnknownTicketReturnsNotFound()
    {
        using var response = await Api.GetAsync(Guid.NewGuid());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("error").GetString(), Is.EqualTo("Ticket not found."));
    }

    [TestCase("Open", "Open")]
    [TestCase("Open", "Resolved")]
    [TestCase("InProgress", "Open")]
    [TestCase("InProgress", "InProgress")]
    [TestCase("Resolved", "Open")]
    [TestCase("Resolved", "InProgress")]
    [TestCase("Resolved", "Resolved")]
    public async Task RejectedStatusTransitionPreservesTicketAndDiscussion(string initialStatus, string requestedStatus)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket("High"));
        if (initialStatus is "InProgress" or "Resolved")
        {
            using var started = await Api.ChangeStatusAsync(ticket.Id, "InProgress");
            Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        if (initialStatus == "Resolved")
        {
            using var resolved = await Api.ChangeStatusAsync(ticket.Id, "Resolved");
            Assert.That(resolved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        using var commentResponse = await Api.AddCommentAsync(ticket.Id, "Keep the investigation history.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Create comment response was empty.");

        using var changed = await Api.ChangeStatusAsync(ticket.Id, requestedStatus);
        Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        using var error = JsonDocument.Parse(await changed.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("error").GetString(), Is.EqualTo("Status transition is not allowed."));

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        using var commentsResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(ticket.Id));
            Assert.That(saved.Title, Is.EqualTo(ticket.Title));
            Assert.That(saved.Description, Is.EqualTo(ticket.Description));
            Assert.That(saved.Priority, Is.EqualTo(ticket.Priority));
            Assert.That(saved.Status, Is.EqualTo(initialStatus));
            Assert.That(saved.CreatedAt, Is.EqualTo(ticket.CreatedAt));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
            Assert.That(comments[0].Id, Is.EqualTo(comment.Id));
            Assert.That(comments[0].Body, Is.EqualTo(comment.Body));
            Assert.That(comments[0].CreatedAt, Is.EqualTo(comment.CreatedAt));
        }
    }

    [TestCase("Open", "InProgress")]
    [TestCase("InProgress", "Resolved")]
    public async Task ConcurrentStatusChangesAdvanceWorkflowOnlyOnce(string initialStatus, string nextStatus)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        if (initialStatus == "InProgress")
        {
            using var started = await Api.ChangeStatusAsync(ticket.Id, initialStatus);
            Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        using var comment = await Api.AddCommentAsync(ticket.Id, "Preserve the discussion during concurrent updates.");
        Assert.That(comment.StatusCode, Is.EqualTo(HttpStatusCode.Created));

        var responses = await Task.WhenAll(
            Api.ChangeStatusAsync(ticket.Id, nextStatus),
            Api.ChangeStatusAsync(ticket.Id, nextStatus));
        using var first = responses[0];
        using var second = responses[1];
        Assert.That(responses.Select(response => response.StatusCode),
            Is.EquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
        var accepted = await responses.Single(response => response.StatusCode == HttpStatusCode.OK)
            .Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Status response was empty.");
        using var error = JsonDocument.Parse(await responses.Single(response => response.StatusCode == HttpStatusCode.Conflict)
            .Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("error").GetString(), Is.EqualTo("Status transition is not allowed."));

        using var savedResponse = await Api.GetAsync(ticket.Id);
        Assert.That(savedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await savedResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");
        foreach (var result in new[] { accepted, saved })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Id, Is.EqualTo(ticket.Id));
                Assert.That(result.Status, Is.EqualTo(nextStatus));
                Assert.That(result.CommentCount, Is.EqualTo(1));
            }
        }
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.GetStatusAsync(ticket.Id), Is.EqualTo(nextStatus));
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.EqualTo(1));
    }

    [Test]
    public async Task FiltersIgnoreCaseAndSurroundingSpaces()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket("High"));
        using var changed = await Api.ChangeStatusAsync(ticket.Id, "InProgress");
        Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var response = await Api.ListAsync(ticket.Title, "  high  ", "  inprogress  ");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(matches.Select(match => match.Id), Is.EqualTo(new[] { ticket.Id }));
    }

    [Test]
    public async Task StatusFiltersFollowTicketThroughTheWholeWorkflow()
    {
        var original = await Data.CreateAsync(TicketData.NewTicket("High"));
        using var commentResponse = await Api.AddCommentAsync(original.Id, "Investigation and resolution notes.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Comment response was empty.");
        var statuses = new[] { "Open", "InProgress", "Resolved" };
        var database = new TicketDatabase(Settings.DatabaseConnection);
        foreach (var currentStatus in statuses)
        {
            if (currentStatus != "Open")
            {
                using var changed = await Api.ChangeStatusAsync(original.Id, currentStatus);
                Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
            foreach (var filterStatus in statuses)
            {
                using var response = await Api.ListAsync(original.Title, "High", filterStatus);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
                    ?? throw new AssertionException("Filtered list response was empty.");
                if (filterStatus != currentStatus)
                {
                    Assert.That(matches, Is.Empty, $"Ticket in {currentStatus} must not match {filterStatus}.");
                    continue;
                }
                Assert.That(matches, Has.Count.EqualTo(1));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(matches[0].Id, Is.EqualTo(original.Id));
                    Assert.That(matches[0].Title, Is.EqualTo(original.Title));
                    Assert.That(matches[0].Description, Is.EqualTo(original.Description));
                    Assert.That(matches[0].Priority, Is.EqualTo(original.Priority));
                    Assert.That(matches[0].Status, Is.EqualTo(currentStatus));
                    Assert.That(matches[0].CreatedAt, Is.EqualTo(original.CreatedAt));
                    Assert.That(matches[0].CommentCount, Is.EqualTo(1));
                }
            }
            Assert.That(await database.GetStatusAsync(original.Id), Is.EqualTo(currentStatus));
            Assert.That(await database.CountCommentsAsync(original.Id), Is.EqualTo(1));
        }

        using var commentsResponse = await Api.GetCommentsAsync(original.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments.Select(item => (item.Id, item.Body, item.CreatedAt)),
            Is.EqualTo(new[] { (comment.Id, comment.Body, comment.CreatedAt) }));
    }

    [Test]
    public async Task ListRequiresTicketsToMatchAllActiveFilters()
    {
        var marker = $"Combined filters {Guid.NewGuid():N}";
        var matchRequest = TicketData.NewTicket("High");
        matchRequest.Title = $"{marker} expected";
        var match = await Data.CreateAsync(matchRequest);

        var otherPriorityRequest = TicketData.NewTicket("Low");
        otherPriorityRequest.Title = $"{marker} different priority";
        var otherPriority = await Data.CreateAsync(otherPriorityRequest);

        var otherStatusRequest = TicketData.NewTicket("High");
        otherStatusRequest.Title = $"{marker} different status";
        await Data.CreateAsync(otherStatusRequest);

        var otherTitle = await Data.CreateAsync(TicketData.NewTicket("High"));
        foreach (var ticket in new[] { match, otherPriority, otherTitle })
        {
            using var changed = await Api.ChangeStatusAsync(ticket.Id, "InProgress");
            Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        using var response = await Api.ListAsync(marker, "High", "InProgress");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var results = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(results.Select(ticket => ticket.Id), Is.EqualTo(new[] { match.Id }));
    }

    [Test]
    public async Task EditingTicketUpdatesSearchAndPriorityFilterMembership()
    {
        var oldMarker = $"Before {Guid.NewGuid():N}";
        var newMarker = $"After {Guid.NewGuid():N}";
        var request = TicketData.NewTicket("Low");
        request.Title = oldMarker;
        request.Description = oldMarker;
        var original = await Data.CreateAsync(request);
        using var started = await Api.ChangeStatusAsync(original.Id, "InProgress");
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var commentResponse = await Api.AddCommentAsync(original.Id, "Existing investigation.");
        Assert.That(commentResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var comment = await commentResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Comment response was empty.");
        using var initialResponse = await Api.ListAsync(oldMarker, "Low", "InProgress");
        Assert.That(initialResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var initial = await initialResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("Initial list response was empty.");
        Assert.That(initial.Select(ticket => ticket.Id), Is.EqualTo(new[] { original.Id }));

        var update = new CreateTicketRequest { Title = newMarker, Description = newMarker, Priority = "High" };
        using var updated = await Api.UpdateAsync(original.Id, update);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        foreach (var filter in new[] { (oldMarker, ""), (newMarker, "Low") })
        {
            using var excludedResponse = await Api.ListAsync(filter.Item1, filter.Item2, "InProgress");
            Assert.That(excludedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var excluded = await excludedResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
                ?? throw new AssertionException("Excluded list response was empty.");
            Assert.That(excluded, Is.Empty);
        }

        using var currentResponse = await Api.ListAsync(newMarker, "High", "InProgress");
        Assert.That(currentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var current = await currentResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("Current list response was empty.");
        Assert.That(current, Has.Count.EqualTo(1));
        using var commentsResponse = await Api.GetCommentsAsync(original.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current[0].Id, Is.EqualTo(original.Id));
            Assert.That(current[0].Title, Is.EqualTo(newMarker));
            Assert.That(current[0].Description, Is.EqualTo(newMarker));
            Assert.That(current[0].Priority, Is.EqualTo("High"));
            Assert.That(current[0].Status, Is.EqualTo("InProgress"));
            Assert.That(current[0].CreatedAt, Is.EqualTo(original.CreatedAt));
            Assert.That(current[0].CommentCount, Is.EqualTo(1));
            Assert.That(comments.Select(item => (item.Id, item.Body, item.CreatedAt)),
                Is.EqualTo(new[] { (comment.Id, comment.Body, comment.CreatedAt) }));
        }
    }

    [Test]
    public async Task SearchMatchesDescriptionsAcrossCaseAndTrimsTheQuery()
    {
        var marker = $"Shipment {Guid.NewGuid():N}";
        var matchRequest = TicketData.NewTicket();
        matchRequest.Description = $"Follow up about {marker} tomorrow.";
        var match = await Data.CreateAsync(matchRequest);
        var unrelatedRequest = TicketData.NewTicket();
        unrelatedRequest.Description = "Follow up about a different shipment tomorrow.";
        await Data.CreateAsync(unrelatedRequest);

        using var response = await Api.ListAsync($"  {marker.ToUpperInvariant()}  ", "", "");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var results = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");
        Assert.That(results.Select(ticket => ticket.Id), Is.EqualTo(new[] { match.Id }));
    }

    [TestCase("%")]
    [TestCase("_")]
    public async Task SearchTreatsWildcardCharactersAsLiteralText(string character)
    {
        var marker = $"Literal {Guid.NewGuid():N}";
        var query = $"{marker}{character}end";
        var titleRequest = TicketData.NewTicket();
        titleRequest.Title = query;
        var titleMatch = await Data.CreateAsync(titleRequest);
        var descriptionRequest = TicketData.NewTicket();
        descriptionRequest.Description = $"Follow up about {query} tomorrow.";
        var descriptionMatch = await Data.CreateAsync(descriptionRequest);

        var otherTitleRequest = TicketData.NewTicket();
        otherTitleRequest.Title = $"{marker}xend";
        await Data.CreateAsync(otherTitleRequest);
        var otherDescriptionRequest = TicketData.NewTicket();
        otherDescriptionRequest.Description = $"Follow up about {marker}xend tomorrow.";
        await Data.CreateAsync(otherDescriptionRequest);

        using var response = await Api.ListAsync(query, "", "");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var results = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(results.Select(ticket => ticket.Id),
            Is.EquivalentTo(new[] { titleMatch.Id, descriptionMatch.Id }));
    }

    [Test]
    public async Task PrioritySortPlacesUrgentTicketsFirst()
    {
        var marker = $"Priority order {Guid.NewGuid():N}";
        foreach (var priority in new[] { "Low", "High", "Normal" })
        {
            var request = TicketData.NewTicket(priority);
            request.Title = $"{marker} {priority}";
            await Data.CreateAsync(request);
        }

        using var response = await Api.ListAsync(marker, "", "", "priority");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(matches.Select(match => match.Priority),
            Is.EqualTo(new[] { "High", "Normal", "Low" }));
    }

    [Test]
    public async Task StatusSortFollowsTheWorkflowOrder()
    {
        var marker = $"Status order {Guid.NewGuid():N}";
        var open = TicketData.NewTicket();
        open.Title = $"{marker} open";
        await Data.CreateAsync(open);

        var active = TicketData.NewTicket();
        active.Title = $"{marker} active";
        var activeTicket = await Data.CreateAsync(active);
        using var activated = await Api.ChangeStatusAsync(activeTicket.Id, "InProgress");
        Assert.That(activated.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var resolved = TicketData.NewTicket();
        resolved.Title = $"{marker} resolved";
        var resolvedTicket = await Data.CreateAsync(resolved);
        using var started = await Api.ChangeStatusAsync(resolvedTicket.Id, "InProgress");
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var completed = await Api.ChangeStatusAsync(resolvedTicket.Id, "Resolved");
        Assert.That(completed.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var response = await Api.ListAsync(marker, "", "", "status");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(matches.Select(match => match.Status),
            Is.EqualTo(new[] { "Open", "InProgress", "Resolved" }));
    }

    [Test]
    public async Task CommentSortBreaksTiesByTitleAndUpdatesAfterNewComments()
    {
        var marker = $"Discussion order {Guid.NewGuid():N}";
        var quietRequest = TicketData.NewTicket();
        quietRequest.Title = $"{marker} 0 quiet";
        var quiet = await Data.CreateAsync(quietRequest);
        var firstRequest = TicketData.NewTicket();
        firstRequest.Title = $"{marker} A discussion";
        var first = await Data.CreateAsync(firstRequest);
        var lastRequest = TicketData.NewTicket();
        lastRequest.Title = $"{marker} Z discussion";
        var last = await Data.CreateAsync(lastRequest);

        foreach (var ticket in new[] { last, first })
        {
            using var comment = await Api.AddCommentAsync(ticket.Id, "Investigation has started.");
            Assert.That(comment.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        }

        using var initialResponse = await Api.ListAsync(marker, "", "", "comments");
        Assert.That(initialResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var initial = await initialResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("Initial list response was empty.");
        Assert.That(initial.Select(ticket => ticket.Id),
            Is.EqualTo(new[] { first.Id, last.Id, quiet.Id }));
        Assert.That(initial.Select(ticket => ticket.CommentCount), Is.EqualTo(new[] { 1, 1, 0 }));

        using var added = await Api.AddCommentAsync(last.Id, "Customer supplied additional information.");
        Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.Created));

        using var updatedResponse = await Api.ListAsync(marker, "", "", "comments");
        Assert.That(updatedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var updated = await updatedResponse.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("Updated list response was empty.");
        Assert.That(updated.Select(ticket => ticket.Id),
            Is.EqualTo(new[] { last.Id, first.Id, quiet.Id }));
        Assert.That(updated.Select(ticket => ticket.CommentCount), Is.EqualTo(new[] { 2, 1, 0 }));
    }

    [Test]
    public async Task NewestSortPlacesRecentlyCreatedTicketsFirst()
    {
        var marker = $"Creation order {Guid.NewGuid():N}";
        var olderRequest = TicketData.NewTicket();
        olderRequest.Title = $"{marker} older";
        var older = await Data.CreateAsync(olderRequest);
        await Task.Delay(10);
        var newerRequest = TicketData.NewTicket();
        newerRequest.Title = $"{marker} newer";
        var newer = await Data.CreateAsync(newerRequest);

        using var response = await Api.ListAsync(marker, "", "", "newest");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(matches.Select(match => match.Id),
            Is.EqualTo(new[] { newer.Id, older.Id }));
    }

    [Test]
    public async Task OldestSortPlacesEarlierCreatedTicketsFirst()
    {
        var marker = $"Oldest order {Guid.NewGuid():N}";
        var olderRequest = TicketData.NewTicket();
        olderRequest.Title = $"{marker} older";
        var older = await Data.CreateAsync(olderRequest);
        await Task.Delay(10);
        var newerRequest = TicketData.NewTicket();
        newerRequest.Title = $"{marker} newer";
        var newer = await Data.CreateAsync(newerRequest);

        using var response = await Api.ListAsync(marker, "", "", "oldest");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var matches = await response.Content.ReadFromJsonAsync<List<TicketResponse>>()
            ?? throw new AssertionException("List response was empty.");

        Assert.That(matches.Select(match => match.Id),
            Is.EqualTo(new[] { older.Id, newer.Id }));
    }

    [Test]
    public async Task UnsupportedSortIsRejected()
    {
        using var response = await Api.ListAsync("", "", "", "recent");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("errors").GetProperty("sort")[0].GetString(),
            Is.EqualTo("Sort must be priority, status, comments, newest or oldest."));
    }

    [TestCase("urgent", "", "priority", "Priority must be Low, Normal or High.")]
    [TestCase("", "waiting", "status", "Status must be Open, InProgress or Resolved.")]
    public async Task UnsupportedFilterIsRejected(
        string priority,
        string status,
        string field,
        string message)
    {
        using var response = await Api.ListAsync("", priority, status);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("errors").GetProperty(field)[0].GetString(),
            Is.EqualTo(message));
    }

    [Test]
    public async Task DeletingTicketRemovesOnlyItsOwnCommentsFromDatabase()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        var other = await Data.CreateAsync(TicketData.NewTicket());
        using var first = await Api.AddCommentAsync(ticket.Id, "First note to remove.");
        using var second = await Api.AddCommentAsync(ticket.Id, "Second note to remove.");
        using var retained = await Api.AddCommentAsync(other.Id, "This discussion must remain.");
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(retained.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.EqualTo(2));
        Assert.That(await database.CountCommentsAsync(other.Id), Is.EqualTo(1));

        using var deleted = await Api.DeleteAsync(ticket.Id);
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        using var missingTicket = await Api.GetAsync(ticket.Id);
        using var missingComments = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(missingTicket.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missingComments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.Zero);
        Assert.That(await database.CountCommentsAsync(other.Id), Is.EqualTo(1));

        using var otherComments = await Api.GetCommentsAsync(other.Id);
        Assert.That(otherComments.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await otherComments.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments.Select(comment => comment.Body),
            Is.EqualTo(new[] { "This discussion must remain." }));
    }

    [Test]
    public async Task ConcurrentDeletesRemoveTicketAndDiscussionOnlyOnce()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        var other = await Data.CreateAsync(TicketData.NewTicket());
        using var removed = await Api.AddCommentAsync(ticket.Id, "Discussion to delete.");
        using var retained = await Api.AddCommentAsync(other.Id, "Independent discussion.");
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(retained.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var retainedComment = await retained.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Retained comment response was empty.");

        var firstTask = Api.DeleteAsync(ticket.Id);
        var secondTask = Api.DeleteAsync(ticket.Id);
        using var first = await firstTask;
        using var second = await secondTask;
        Assert.That(new[] { first.StatusCode, second.StatusCode },
            Is.EquivalentTo(new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound }));
        var rejected = first.StatusCode == HttpStatusCode.NotFound ? first : second;
        using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("error").GetString(), Is.EqualTo("Ticket not found."));
        using var missing = await Api.GetAsync(ticket.Id);
        using var missingComments = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missingComments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        using var otherResponse = await Api.GetAsync(other.Id);
        Assert.That(otherResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await otherResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Other ticket response was empty.");
        using var commentsResponse = await Api.GetCommentsAsync(other.Id);
        Assert.That(commentsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await commentsResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Other comments response was empty.");
        var database = new TicketDatabase(Settings.DatabaseConnection);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(other.Id));
            Assert.That(saved.Title, Is.EqualTo(other.Title));
            Assert.That(saved.Description, Is.EqualTo(other.Description));
            Assert.That(saved.Priority, Is.EqualTo(other.Priority));
            Assert.That(saved.Status, Is.EqualTo(other.Status));
            Assert.That(saved.CreatedAt, Is.EqualTo(other.CreatedAt));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
            Assert.That(comments.Select(comment => (comment.Id, comment.Body, comment.CreatedAt)),
                Is.EqualTo(new[] { (retainedComment.Id, retainedComment.Body, retainedComment.CreatedAt) }));
            Assert.That(await database.GetStatusAsync(ticket.Id), Is.Null);
            Assert.That(await database.CountCommentsAsync(ticket.Id), Is.Zero);
            Assert.That(await database.CountCommentsAsync(other.Id), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task CommentingOnDeletedTicketDoesNotCreateOrphanComments()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var original = await Api.AddCommentAsync(ticket.Id, "Original discussion.");
        Assert.That(original.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var deleted = await Api.DeleteAsync(ticket.Id);
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        using var response = await Api.AddCommentAsync(ticket.Id, "Late comment after deletion.");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("error").GetString(), Is.EqualTo("Ticket not found."));

        using var comments = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(comments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.GetStatusAsync(ticket.Id), Is.Null);
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.Zero);
    }

    [Test]
    public async Task ConcurrentCommentsAreBothPersistedAndCounted()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        var firstTask = Api.AddCommentAsync(ticket.Id, "Customer supplied logs.");
        var secondTask = Api.AddCommentAsync(ticket.Id, "Support started investigation.");
        using var firstResponse = await firstTask;
        using var secondResponse = await secondTask;
        Assert.That(firstResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(secondResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var first = await firstResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("First comment response was empty.");
        var second = await secondResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Second comment response was empty.");
        Assert.That(first.Id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(second.Id, Is.Not.EqualTo(Guid.Empty).And.Not.EqualTo(first.Id));

        using var listResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await listResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        Assert.That(comments.Select(comment => (comment.Id, comment.Body)),
            Is.EquivalentTo(new[]
            {
                (first.Id, "Customer supplied logs."),
                (second.Id, "Support started investigation.")
            }));

        using var ticketResponse = await Api.GetAsync(ticket.Id);
        Assert.That(ticketResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await ticketResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Ticket response was empty.");
        Assert.That(saved.CommentCount, Is.EqualTo(2));
        var database = new TicketDatabase(Settings.DatabaseConnection);
        Assert.That(await database.CountCommentsAsync(ticket.Id), Is.EqualTo(2));
    }

    [Test]
    public async Task TicketDiscussionsRemainIsolatedAcrossInterleavedComments()
    {
        var first = await Data.CreateAsync(TicketData.NewTicket());
        var second = await Data.CreateAsync(TicketData.NewTicket());
        var empty = await Data.CreateAsync(TicketData.NewTicket());
        using var firstResponse = await Api.AddCommentAsync(first.Id, "First ticket: initial notes.");
        using var secondResponse = await Api.AddCommentAsync(second.Id, "Second ticket: private discussion.");
        using var followUpResponse = await Api.AddCommentAsync(first.Id, "First ticket: follow-up notes.");
        Assert.That(firstResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(secondResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(followUpResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var initial = await firstResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Initial comment response was empty.");
        var other = await secondResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Other comment response was empty.");
        var followUp = await followUpResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Follow-up comment response was empty.");
        var database = new TicketDatabase(Settings.DatabaseConnection);
        var cases = new[]
        {
            (Ticket: first, Comments: new[] { initial, followUp }),
            (Ticket: second, Comments: new[] { other }),
            (Ticket: empty, Comments: Array.Empty<CommentResponse>())
        };

        foreach (var item in cases)
        {
            using var response = await Api.GetCommentsAsync(item.Ticket.Id);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var comments = await response.Content.ReadFromJsonAsync<List<CommentResponse>>()
                ?? throw new AssertionException("Comments response was empty.");
            Assert.That(comments.Select(comment => (comment.Id, comment.Body, comment.CreatedAt)),
                Is.EquivalentTo(item.Comments.Select(comment => (comment.Id, comment.Body, comment.CreatedAt))));
            using var ticketResponse = await Api.GetAsync(item.Ticket.Id);
            Assert.That(ticketResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var saved = await ticketResponse.Content.ReadFromJsonAsync<TicketResponse>()
                ?? throw new AssertionException("Ticket response was empty.");
            Assert.That(saved.CommentCount, Is.EqualTo(item.Comments.Length));
            Assert.That(await database.CountCommentsAsync(item.Ticket.Id), Is.EqualTo(item.Comments.Length));
        }
    }

    [Test]
    public async Task TicketReportsItsCommentCount()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var first = await Api.AddCommentAsync(ticket.Id, "Customer confirmed the issue.");
        using var second = await Api.AddCommentAsync(ticket.Id, "Investigation has started.");
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Created));

        using var response = await Api.GetAsync(ticket.Id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await response.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");

        Assert.That(saved.CommentCount, Is.EqualTo(2));
    }

    public static IEnumerable<TestCaseData> InvalidComments()
    {
        yield return new TestCaseData((string?)null).SetName("NullCommentIsRejected");
        yield return new TestCaseData("").SetName("EmptyCommentIsRejected");
        yield return new TestCaseData(" \t\r\n ").SetName("WhitespaceCommentIsRejected");
        yield return new TestCaseData(new string('x', 2001)).SetName("OversizedCommentIsRejected");
    }

    [TestCaseSource(nameof(InvalidComments))]
    public async Task InvalidCommentDoesNotChangeSavedComments(string? comment)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var existingResponse = await Api.AddCommentAsync(ticket.Id, "Existing discussion.");
        Assert.That(existingResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var existing = await existingResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Create comment response was empty.");

        using var response = await Api.AddCommentAsync(ticket.Id, comment);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("errors").GetProperty("body")[0].GetString(),
            Is.EqualTo("Comment must contain 1 to 2000 characters."));

        using var listResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await listResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");
        using var ticketResponse = await Api.GetAsync(ticket.Id);
        Assert.That(ticketResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var saved = await ticketResponse.Content.ReadFromJsonAsync<TicketResponse>()
            ?? throw new AssertionException("Get response was empty.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(comments.Select(item => item.Id), Is.EqualTo(new[] { existing.Id }));
            Assert.That(comments[0].Body, Is.EqualTo("Existing discussion."));
            Assert.That(saved.CommentCount, Is.EqualTo(1));
        }
    }

    [TestCase(1)]
    [TestCase(2000)]
    public async Task CommentLengthBoundariesAreAcceptedAfterTrimming(int length)
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        var body = new string('x', length);
        using var response = await Api.AddCommentAsync(ticket.Id, $" \t{body}\r\n ");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var created = await response.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Create comment response was empty.");

        using var listResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await listResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(created.Body, Is.EqualTo(body));
            Assert.That(comments.Select(item => item.Id), Is.EqualTo(new[] { created.Id }));
            Assert.That(comments[0].Body, Is.EqualTo(body));
        }
    }

    [Test]
    public async Task CommentTimestampIsConsistentAcrossResponses()
    {
        var ticket = await Data.CreateAsync(TicketData.NewTicket());
        using var createdResponse = await Api.AddCommentAsync(ticket.Id, "Timestamp contract check.");
        Assert.That(createdResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var created = await createdResponse.Content.ReadFromJsonAsync<CommentResponse>()
            ?? throw new AssertionException("Create comment response was empty.");

        using var listResponse = await Api.GetCommentsAsync(ticket.Id);
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var comments = await listResponse.Content.ReadFromJsonAsync<List<CommentResponse>>()
            ?? throw new AssertionException("Comments response was empty.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.CreatedAt, Is.Not.EqualTo(default(DateTimeOffset)));
            Assert.That(comments, Has.Count.EqualTo(1));
            Assert.That(comments[0].CreatedAt, Is.EqualTo(created.CreatedAt));
        }
    }
}
