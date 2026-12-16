const byId = (id) => document.getElementById(id);
const localDateTimeFormatter = new Intl.DateTimeFormat(undefined, {
  dateStyle: "medium",
  timeStyle: "short",
});
let currentTicket = null;
let editingId = null;
let ticketListRequestId = 0;
let ticketDetailRequestId = 0;

async function request(path, options = {}) {
  const response = await fetch(path, {
    ...options,
    headers: { "Content-Type": "application/json", ...options.headers },
  });
  if (response.status === 204) return null;
  let body;
  try {
    body = await response.json();
  } catch {
    throw new Error(
      response.ok
        ? "The server returned an invalid response."
        : "The request could not be completed.",
    );
  }
  if (!response.ok) {
    const errors = body.errors
      ? Object.values(body.errors).flat().join(" ")
      : null;
    throw new Error(
      errors || body.error || "The request could not be completed.",
    );
  }
  return body;
}

function showError(error) {
  byId("error").textContent = error.message;
  byId("error").hidden = false;
}

function showView(view) {
  for (const name of ["list", "form", "detail"]) {
    byId(`${name}-view`).hidden = name !== view;
  }
  byId("error").hidden = true;
}

async function loadTickets() {
  const requestId = ++ticketListRequestId;
  const query = new URLSearchParams({
    search: byId("search").value,
    priority: byId("filter-priority").value,
    status: byId("filter-status").value,
    sort: byId("sort").value,
  });
  let tickets;
  try {
    tickets = await request(`/api/tickets?${query}`);
  } catch (error) {
    if (requestId !== ticketListRequestId) return;
    throw error;
  }
  if (requestId !== ticketListRequestId) return;
  const rows = byId("ticket-rows");
  rows.replaceChildren();
  for (const ticket of tickets) {
    const row = document.createElement("tr");
    const title = document.createElement("td");
    const link = document.createElement("a");
    link.href = `#tickets/${ticket.id}`;
    link.textContent = ticket.title;
    title.append(link);
    row.append(title);
    for (const value of [ticket.priority, ticket.status, ticket.commentCount]) {
      const cell = document.createElement("td");
      cell.textContent = value;
      row.append(cell);
    }
    rows.append(row);
  }
  byId("result-count").textContent = `${tickets.length} ticket(s)`;
  byId("empty-list").hidden = tickets.length !== 0;
}

function openForm(ticket = null) {
  ticketDetailRequestId++;
  editingId = ticket?.id || null;
  byId("form-heading").textContent = ticket ? "Edit ticket" : "New ticket";
  byId("ticket-title").value = ticket?.title || "";
  byId("ticket-description").value = ticket?.description || "";
  byId("ticket-priority").value = ticket?.priority || "Normal";
  byId("title-error").hidden = true;
  byId("ticket-title").removeAttribute("aria-invalid");
  showView("form");
}

function isCurrentDetail(id, requestId) {
  return (
    requestId === ticketDetailRequestId && location.hash === `#tickets/${id}`
  );
}

async function loadDetail(id) {
  const requestId = ++ticketDetailRequestId;
  let ticket;
  try {
    ticket = await request(`/api/tickets/${id}`);
  } catch (error) {
    if (!isCurrentDetail(id, requestId)) return;
    throw error;
  }
  if (!isCurrentDetail(id, requestId)) return;
  if (currentTicket?.id !== ticket.id) byId("comment-body").value = "";
  currentTicket = ticket;
  byId("detail-title").textContent = currentTicket.title;
  byId("detail-description").textContent = currentTicket.description;
  byId("detail-priority").textContent = currentTicket.priority;
  byId("detail-status").textContent = currentTicket.status;
  const createdTime = byId("detail-created").querySelector("time");
  createdTime.dateTime = currentTicket.createdAt;
  createdTime.textContent = localDateTimeFormatter.format(
    new Date(currentTicket.createdAt),
  );
  byId("start-work").hidden = currentTicket.status !== "Open";
  byId("resolve").hidden = currentTicket.status !== "InProgress";
  await loadComments(id, requestId);
  if (!isCurrentDetail(id, requestId)) return;
  showView("detail");
}

async function loadComments(
  id = currentTicket.id,
  requestId = ticketDetailRequestId,
) {
  let comments;
  try {
    comments = await request(`/api/tickets/${id}/comments`);
  } catch (error) {
    if (!isCurrentDetail(id, requestId)) return;
    throw error;
  }
  if (!isCurrentDetail(id, requestId)) return;
  byId("comments-heading").textContent = `Comments (${comments.length})`;
  byId("comments").replaceChildren();
  for (const comment of comments) {
    const item = document.createElement("li");
    const body = document.createElement("span");
    body.className = "comment-body";
    body.textContent = comment.body;
    const time = document.createElement("time");
    time.dateTime = comment.createdAt;
    time.textContent = localDateTimeFormatter.format(
      new Date(comment.createdAt),
    );
    item.append(body, time);
    byId("comments").append(item);
  }
}

async function changeStatus(status, button) {
  const id = currentTicket.id;
  const requestId = ticketDetailRequestId;
  button.disabled = true;
  try {
    await request(`/api/tickets/${id}/status`, {
      method: "PATCH",
      body: JSON.stringify({ status }),
    });
    if (!isCurrentDetail(id, requestId)) return;
    await loadDetail(id).catch(showError);
  } catch (error) {
    if (isCurrentDetail(id, requestId)) showError(error);
  } finally {
    button.disabled = false;
  }
}

async function route() {
  const hash = location.hash;
  if (hash === "#new") {
    openForm();
  } else if (hash.startsWith("#tickets/")) {
    await loadDetail(hash.slice("#tickets/".length));
  } else {
    showView("list");
    await loadTickets();
  }
}

byId("filters").addEventListener("submit", async (event) => {
  event.preventDefault();
  try {
    await loadTickets();
  } catch (error) {
    showError(error);
  }
});

byId("clear-filters").addEventListener("click", async () => {
  byId("filters").reset();
  try {
    await loadTickets();
  } catch (error) {
    showError(error);
  }
});

byId("ticket-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const title = byId("ticket-title").value.trim();
  if (title.length === 0 || title.length > 120) {
    byId("title-error").hidden = false;
    byId("ticket-title").setAttribute("aria-invalid", "true");
    byId("ticket-title").focus();
    return;
  }
  const button = event.submitter;
  button.disabled = true;
  try {
    const ticket = await request(
      editingId ? `/api/tickets/${editingId}` : "/api/tickets",
      {
        method: editingId ? "PUT" : "POST",
        body: JSON.stringify({
          title,
          description: byId("ticket-description").value,
          priority: byId("ticket-priority").value,
        }),
      },
    );
    if (location.hash === `#tickets/${ticket.id}`) await loadDetail(ticket.id);
    else location.hash = `#tickets/${ticket.id}`;
  } catch (error) {
    showError(error);
  } finally {
    button.disabled = false;
  }
});

byId("edit").addEventListener("click", () => openForm(currentTicket));
byId("start-work").addEventListener("click", (event) =>
  changeStatus("InProgress", event.currentTarget),
);
byId("resolve").addEventListener("click", (event) =>
  changeStatus("Resolved", event.currentTarget),
);
byId("delete").addEventListener("click", () =>
  byId("delete-dialog").showModal(),
);
byId("cancel-delete").addEventListener("click", () =>
  byId("delete-dialog").close(),
);
byId("confirm-delete").addEventListener("click", async () => {
  try {
    await request(`/api/tickets/${currentTicket.id}`, { method: "DELETE" });
    byId("delete-dialog").close();
    location.hash = "#tickets";
  } catch (error) {
    byId("delete-dialog").close();
    showError(error);
  }
});
byId("comment-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const button = event.submitter;
  button.disabled = true;
  try {
    await request(`/api/tickets/${currentTicket.id}/comments`, {
      method: "POST",
      body: JSON.stringify({ body: byId("comment-body").value }),
    });
    byId("comment-body").value = "";
    await loadComments();
    byId("error").hidden = true;
  } catch (error) {
    showError(error);
  } finally {
    button.disabled = false;
  }
});
byId("cancel").addEventListener("click", async () => {
  try {
    if (editingId) await loadDetail(editingId);
    else location.hash = "#tickets";
  } catch (error) {
    showError(error);
  }
});
window.addEventListener("hashchange", () => route().catch(showError));
route().catch(showError);
