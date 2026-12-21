using IT_Helpdesk_Platform.Hubs;
using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Services;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Controllers
{
    [Authorize]
    public class TicketsController : Controller
    {
        private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Open", "In Progress", "Resolved", "Closed"
        };

        private static readonly HashSet<string> ValidPriorities = new(StringComparer.OrdinalIgnoreCase)
        {
            "Low", "Medium", "High", "Critical"
        };

        private readonly ITicketService _ticketService;
        private readonly ICategoryService _categoryService;
        private readonly UserManager<User> _userManager;
        private readonly IRecommendationService _recommendationService;
        private readonly ITicketPredictionService _predictionService;
        private readonly IHubContext<TicketHub> _hubContext;
        private readonly IWebHostEnvironment _env;

        public TicketsController(
            ITicketService ticketService,
            ICategoryService categoryService,
            UserManager<User> userManager,
            IRecommendationService recommendationService,
            ITicketPredictionService predictionService,
            IHubContext<TicketHub> hubContext,
            IWebHostEnvironment env)
        {
            _ticketService = ticketService;
            _categoryService = categoryService;
            _userManager = userManager;
            _recommendationService = recommendationService;
            _predictionService = predictionService;
            _hubContext = hubContext;
            _env = env;
        }

        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Index(string? searchString, string? statusFilter, string? priorityFilter)
        {
            var tickets = await _ticketService.GetFilteredTicketsAsync(null, searchString, statusFilter, priorityFilter);
            SetViewDataFilters(searchString, statusFilter, priorityFilter);
            return View(tickets);
        }

        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null) return NotFound();
            var ticket = await _ticketService.GetTicketDetailsAsync(id.Value);
            return ticket == null ? NotFound() : View(ticket);
        }

        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Create()
        {
            await PopulateDropdownsAsync();
            return View(new Ticket { Status = "Open", Priority = "Medium" });
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(Ticket ticket, List<IFormFile> Attachments)
        {
            ClearTicketModelState();

            if (ModelState.IsValid)
            {
                try
                {
                    _ticketService.ValidateAttachments(Attachments);
                }
                catch (InvalidOperationException ex)
                {
                    ModelState.AddModelError(string.Empty, ex.Message);
                    await PopulateDropdownsAsync(ticket);
                    return View(ticket);
                }

                ticket.CreatedAt = DateTime.UtcNow;
                _ticketService.ApplyStatusTransition(ticket, ticket.Status ?? "Open");

                await _ticketService.CreateTicketAsync(ticket);

                await _ticketService.ProcessAttachmentsAsync(ticket.Id, Attachments);

                return RedirectToAction(nameof(Index));
            }

            await PopulateDropdownsAsync(ticket);
            return View(ticket);
        }

        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();
            var ticket = await _ticketService.GetTicketDetailsAsync(id.Value);
            if (ticket == null) return NotFound();

            await PopulateDropdownsAsync(ticket);
            return View(ticket);
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,Title,Description,Status,Priority,CreatedAt,DueDate,ResolvedAt,ClosedAt,SatisfactionRating,FeedbackComment,CategoryId,RequesterId,AssignedAgentId")] Ticket ticket)
        {
            if (id != ticket.Id) return NotFound();
            ClearTicketModelState();

            if (ModelState.IsValid)
            {
                try
                {
                    var existing = await _ticketService.GetTicketDetailsAsync(id);
                    if (existing != null && !string.Equals(existing.Priority, ticket.Priority, StringComparison.OrdinalIgnoreCase))
                    {
                        ticket.DueDate = _ticketService.CalculateDueDate(ticket.Priority, existing.CreatedAt);
                    }

                    _ticketService.ApplyStatusTransition(
                        ticket,
                        ticket.Status ?? "Open",
                        existing?.Status,
                        existing?.ResolvedAt,
                        existing?.ClosedAt);

                    await _ticketService.UpdateTicketAsync(ticket);
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!_ticketService.TicketExists(ticket.Id)) return NotFound();
                    else throw;
                }
                return RedirectToAction(nameof(Index));
            }
            await PopulateDropdownsAsync(ticket);
            return View(ticket);
        }

        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();
            var ticket = await _ticketService.GetTicketDetailsAsync(id.Value);
            return ticket == null ? NotFound() : View(ticket);
        }

        [HttpPost, ActionName("Delete")]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            await _ticketService.DeleteTicketAsync(id);
            return RedirectToAction(nameof(Index));
        }

        public async Task<IActionResult> MyTickets(string searchString, string statusFilter, string priorityFilter)
        {
            var currentUser = await _userManager.GetUserAsync(User);
            var tickets = await _ticketService.GetFilteredTicketsAsync(currentUser?.Id ?? 0, searchString, statusFilter, priorityFilter);

            SetViewDataFilters(searchString, statusFilter, priorityFilter);
            return View(tickets);
        }

        [Authorize(Roles = "Admin, Agent")]
        public async Task<IActionResult> AllTickets(string searchString, string statusFilter, string priorityFilter)
        {
            var tickets = await _ticketService.GetFilteredTicketsAsync(null, searchString, statusFilter, priorityFilter);
            SetViewDataFilters(searchString, statusFilter, priorityFilter);
            return View(tickets);
        }

        [HttpGet]
        public async Task<IActionResult> SubmitTicket()
        {
            await PopulateDropdownsAsync();
            return View(new SubmitTicketViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SubmitTicket(SubmitTicketViewModel model)
        {
            ModelState.Remove("Attachments");
            ModelState.Remove("UploadsBrute");

            // Auto-classify only fields left on Auto/empty using ML.NET (never override explicit user choices)
            bool needsCategoryPrediction = !model.CategoryId.HasValue || model.CategoryId.Value <= 0;
            bool needsPriorityPrediction = string.IsNullOrWhiteSpace(model.Priority) ||
                                           string.Equals(model.Priority, "Auto", StringComparison.OrdinalIgnoreCase);

            if (needsCategoryPrediction || needsPriorityPrediction)
            {
                var prediction = _predictionService.PredictMetadata(model.Title ?? "", model.Description ?? "");
                var allCategories = _categoryService.GetAllCategories().ToList();

                if (needsCategoryPrediction)
                {
                    var matchedCategory = allCategories.FirstOrDefault(c =>
                        string.Equals(c.Name, prediction.PredictedCategory, StringComparison.OrdinalIgnoreCase))
                        ?? allCategories.FirstOrDefault();

                    if (matchedCategory != null)
                    {
                        model.CategoryId = matchedCategory.Id;
                        ModelState.Remove(nameof(model.CategoryId));
                    }
                    else
                    {
                        ModelState.AddModelError(nameof(model.CategoryId), "No ticket categories are configured in the system.");
                    }
                }

                if (needsPriorityPrediction)
                {
                    var predictedPriority = prediction.PredictedPriority;
                    model.Priority = !string.IsNullOrWhiteSpace(predictedPriority) && ValidPriorities.Contains(predictedPriority)
                        ? predictedPriority
                        : "Medium";
                    ModelState.Remove(nameof(model.Priority));
                }
            }

            if (ModelState.IsValid && model.CategoryId.HasValue)
            {
                try
                {
                    _ticketService.ValidateAttachments(Request.Form.Files);
                }
                catch (InvalidOperationException ex)
                {
                    ModelState.AddModelError(string.Empty, ex.Message);
                    await PopulateDropdownsAsync();
                    return View(model);
                }

                var currentUser = await _userManager.GetUserAsync(User);

                var ticket = new Ticket
                {
                    Title = model.Title,
                    Description = model.Description,
                    CategoryId = model.CategoryId.Value,
                    Priority = model.Priority,
                    Status = "Open",
                    CreatedAt = DateTime.UtcNow,
                    RequesterId = currentUser?.Id ?? 0
                };

                await _ticketService.CreateTicketAsync(ticket, isUserSubmission: true);

                await _ticketService.ProcessAttachmentsAsync(ticket.Id, Request.Form.Files);

                await NotifyTicketPartiesAsync(
                    ticket,
                    $"New Ticket #{ticket.Id}",
                    $"{ticket.Title} ({ticket.Priority} priority)",
                    "info",
                    notifyStaffAlerts: true,
                    excludeUserId: currentUser?.Id);

                return RedirectToAction(nameof(MyTickets));
            }
            await PopulateDropdownsAsync();
            return View(model);
        }

        [HttpGet]
        public async Task<JsonResult> GetKbSuggestions(string query)
        {
            var suggestions = await _recommendationService.GetRecommendedArticlesAsync(query, topK: 3);
            return Json(suggestions);
        }

        [HttpGet]
        public JsonResult PredictTicketFields(string title, string description)
        {
            var prediction = _predictionService.PredictMetadata(title, description);
            return Json(prediction);
        }

        [HttpGet]
        [Authorize(Roles = "Admin, Agent")]
        public async Task<JsonResult> GetLeastLoadedAgent(int? categoryId)
        {
            var agent = await _ticketService.GetLeastLoadedAgentAsync(categoryId);
            if (agent == null) return Json(new { success = false });

            int workload = await _ticketService.CalculateAgentWorkloadScoreAsync(agent.Id);
            return Json(new
            {
                success = true,
                agentId = agent.Id,
                agentName = $"{agent.FirstName} {agent.LastName}",
                workload = workload
            });
        }

        [HttpGet]
        public async Task<IActionResult> DownloadAttachment(int id)
        {
            var attachment = await _ticketService.GetAttachmentByIdAsync(id);
            if (attachment == null || attachment.Ticket == null) return NotFound();

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return Challenge();

            bool isStaff = currentUser.Role == "Admin" || currentUser.Role == "Agent";
            if (!isStaff && attachment.Ticket.RequesterId != currentUser.Id)
            {
                return Forbid();
            }

            // NFR-02: Clients cannot access attachments uploaded inside internal technician notes
            if (!isStaff && attachment.Comment != null && attachment.Comment.IsInternal)
            {
                return Forbid();
            }

            var physicalPath = TicketService.ResolveAttachmentPhysicalPath(attachment.FilePath, _env);
            if (physicalPath == null || !System.IO.File.Exists(physicalPath))
            {
                return NotFound();
            }

            var provider = new FileExtensionContentTypeProvider();
            if (!provider.TryGetContentType(attachment.FileName, out var contentType))
            {
                contentType = "application/octet-stream";
            }

            Response.Headers["X-Content-Type-Options"] = "nosniff";

            if (TicketService.IsImageFile(attachment.FileName))
            {
                return PhysicalFile(physicalPath, contentType);
            }

            return PhysicalFile(physicalPath, contentType, Path.GetFileName(attachment.FileName));
        }

        public async Task<IActionResult> ViewTicket(int id)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(id);
            if (ticket == null) return NotFound();

            var currentUser = await _userManager.GetUserAsync(User);

            if (currentUser?.Role != "Admin" && currentUser?.Role != "Agent" && ticket.RequesterId != currentUser?.Id)
            {
                return RedirectToAction("UserDashboard", "Home");
            }

            var supportStaff = await _ticketService.GetSupportStaffAsync();
            var workloads = await _ticketService.GetStaffWorkloadScoresAsync();

            var agentsList = supportStaff
                .Where(u => string.Equals(u.Role, "Agent", StringComparison.OrdinalIgnoreCase))
                .OrderBy(u => workloads.GetValueOrDefault(u.Id, 0))
                .Select(u =>
                {
                    int load = workloads.GetValueOrDefault(u.Id, 0);
                    string tier = load <= 3 ? "Low" : (load <= 6 ? "Medium" : "High");
                    return new
                    {
                        Id = u.Id,
                        Name = $"{u.FirstName} {u.LastName} (Load: {load} pts - {tier})"
                    };
                }).ToList();

            var adminsList = supportStaff
                .Where(u => string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase))
                .OrderBy(u => workloads.GetValueOrDefault(u.Id, 0))
                .Select(u =>
                {
                    int load = workloads.GetValueOrDefault(u.Id, 0);
                    string tier = load <= 3 ? "Low" : (load <= 6 ? "Medium" : "High");
                    return new
                    {
                        Id = u.Id,
                        Name = $"{u.FirstName} {u.LastName} (Load: {load} pts - {tier})"
                    };
                }).ToList();

            ViewBag.SupportAgents = agentsList;
            ViewBag.Administrators = adminsList;
            ViewBag.StaffWorkloads = workloads;
            if (ticket.AssignedAgentId.HasValue)
            {
                ViewBag.CurrentAgentLoad = workloads.GetValueOrDefault(ticket.AssignedAgentId.Value, 0);
            }

            bool isStaff = currentUser?.Role == "Admin" || currentUser?.Role == "Agent";
            if (!isStaff && ticket.Comments != null)
            {
                // NFR-02: Enforce strict server-side isolation of internal technician notes from regular clients
                ticket.Comments = ticket.Comments.Where(c => !c.IsInternal).ToList();
            }

            int? requesterFilter = isStaff ? null : currentUser?.Id;

            ViewBag.SimilarTickets = await _recommendationService.GetSimilarResolvedTicketsAsync(id, topK: 3, requesterId: requesterFilter);

            return View(ticket);
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RetrainMlModel()
        {
            await _predictionService.TrainModelFromDatabaseAsync();
            TempData["SuccessMessage"] = "ML.NET ticket classification models retrained successfully from database.";
            return RedirectToAction("AdministratorDashboard", "Home");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddComment(int ticketId, string text, bool isInternal = false)
        {
            var files = Request.HasFormContentType ? Request.Form.Files : null;

            if (string.IsNullOrWhiteSpace(text) && (files == null || files.Count == 0))
                return Json(new { success = false, message = "Comment or attachment cannot be empty." });

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Json(new { success = false, message = "User not found." });

            var ticket = await _ticketService.GetTicketDetailsAsync(ticketId);
            if (ticket == null) return Json(new { success = false, message = "Ticket not found." });

            bool isStaff = user.Role == "Admin" || user.Role == "Agent";
            if (!isStaff && ticket.RequesterId != user.Id)
            {
                return Json(new { success = false, message = "Unauthorized: You cannot comment on someone else's ticket." });
            }

            if (string.Equals(ticket.Status, "Resolved", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ticket.Status, "Closed", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new { success = false, message = "This ticket is resolved/closed and locked for new replies. Reopen it first." });
            }

            if (files != null && files.Count > 0)
            {
                try
                {
                    _ticketService.ValidateAttachments(files);
                }
                catch (InvalidOperationException ex)
                {
                    return Json(new { success = false, message = ex.Message });
                }
            }

            bool finalIsInternal = isStaff && isInternal;

            var comment = new Comment
            {
                TicketId = ticketId,
                UserId = user.Id,
                Text = text ?? "",
                CreatedAt = DateTime.UtcNow,
                IsInternal = finalIsInternal
            };

            await _ticketService.AddCommentAsync(comment);

            var uploadedAttachments = files != null && files.Count > 0
                ? await _ticketService.ProcessAttachmentsAsync(ticketId, files, comment.Id)
                : new List<Attachment>();

            var attachmentDtos = uploadedAttachments.Select(a => new
            {
                id = a.Id,
                fileName = a.FileName,
                url = Url.Action("DownloadAttachment", "Tickets", new { id = a.Id }) ?? $"/Tickets/DownloadAttachment/{a.Id}",
                isImage = TicketService.IsImageFile(a.FileName)
            }).ToList();

            string validProfilePic = "";
            if (!string.IsNullOrEmpty(user.ProfilePicturePath))
            {
                var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
                string picPath = Path.Combine(webRoot, user.ProfilePicturePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (System.IO.File.Exists(picPath))
                {
                    validProfilePic = user.ProfilePicturePath;
                }
            }

            var payload = new
            {
                success = true,
                commentId = comment.Id,
                ticketId = ticketId,
                userName = $"{(user.FirstName ?? "")} {(user.LastName ?? "")}".Trim(),
                date = comment.CreatedAt.ToString("MMM dd, yyyy, HH:mm"),
                text = comment.Text ?? "",
                role = user.Role ?? "User",
                isInternal = finalIsInternal,
                profilePic = validProfilePic,
                isOwn = true,
                attachments = attachmentDtos
            };

            if (finalIsInternal)
            {
                await _hubContext.Clients.Group(TicketHub.StaffGroupName(ticketId))
                    .SendAsync("ReceiveComment", payload);
            }
            else
            {
                await _hubContext.Clients.Groups(TicketHub.PublicGroupName(ticketId), TicketHub.StaffGroupName(ticketId))
                    .SendAsync("ReceiveComment", payload);

                var preview = payload.text.Length > 80 ? payload.text[..80] + "..." : payload.text;
                await NotifyTicketPartiesAsync(
                    ticket,
                    $"New Reply on #{ticketId}",
                    $"{payload.userName}: {preview}",
                    "primary",
                    notifyStaffAlerts: false,
                    excludeUserId: user.Id);
            }

            return Json(payload);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CloseWithFeedback(int ticketId, int? satisfactionRating, string? feedbackComment)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(ticketId);
            if (ticket == null) return NotFound();

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Challenge();

            if (ticket.RequesterId != user.Id && user.Role != "Admin")
            {
                return Forbid();
            }

            if (!string.Equals(ticket.Status, "Resolved", StringComparison.OrdinalIgnoreCase) && user.Role != "Admin")
            {
                TempData["ErrorMessage"] = "Only resolved tickets can be confirmed and closed with CSAT feedback.";
                return RedirectToAction("ViewTicket", new { id = ticketId });
            }

            if (satisfactionRating.HasValue && (satisfactionRating.Value < 1 || satisfactionRating.Value > 5))
            {
                TempData["ErrorMessage"] = "Satisfaction rating must be between 1 and 5 stars.";
                return RedirectToAction("ViewTicket", new { id = ticketId });
            }

            string? prevStatus = ticket.Status;
            DateTime? prevResolvedAt = ticket.ResolvedAt;
            DateTime? prevClosedAt = ticket.ClosedAt;

            _ticketService.ApplyStatusTransition(ticket, "Closed", prevStatus, prevResolvedAt, prevClosedAt);
            if (satisfactionRating.HasValue)
            {
                ticket.SatisfactionRating = satisfactionRating.Value;
            }
            ticket.FeedbackComment = string.IsNullOrWhiteSpace(feedbackComment) ? null : feedbackComment.Trim();

            ClearTicketNavigationProperties(ticket);
            await _ticketService.UpdateTicketAsync(ticket);

            await BroadcastTicketUpdateAsync(ticket);
            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Closed",
                satisfactionRating.HasValue
                    ? $"Requester confirmed resolution (CSAT: {satisfactionRating}/5)."
                    : "Requester confirmed resolution and closed the ticket.",
                "success",
                excludeUserId: user.Id);

            TempData["SuccessMessage"] = "Ticket closed. Thank you for your feedback!";
            return RedirectToAction("ViewTicket", new { id = ticketId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReopenTicket(int ticketId)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(ticketId);
            if (ticket == null) return NotFound();

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Challenge();

            bool isStaff = user.Role == "Admin" || user.Role == "Agent";
            if (!isStaff && ticket.RequesterId != user.Id)
            {
                return Forbid();
            }

            string targetStatus = ticket.AssignedAgentId.HasValue ? "In Progress" : "Open";
            _ticketService.ApplyStatusTransition(ticket, targetStatus, ticket.Status, ticket.ResolvedAt, ticket.ClosedAt);

            ClearTicketNavigationProperties(ticket);
            await _ticketService.UpdateTicketAsync(ticket);

            await BroadcastTicketUpdateAsync(ticket);
            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Reopened",
                $"Ticket status reverted to {targetStatus}.",
                "warning",
                notifyStaffAlerts: true,
                excludeUserId: user.Id);

            TempData["SuccessMessage"] = $"Ticket reopened ({targetStatus}).";
            return RedirectToAction("ViewTicket", new { id = ticketId });
        }

        [HttpPost]
        [Authorize(Roles = "Admin, Agent")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateTicketStatus(int TicketId, string Status, string Priority, int? AssignedAgentId)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(TicketId);
            if (ticket == null) return NotFound();

            if (!ValidStatuses.Contains(Status ?? "") || !ValidPriorities.Contains(Priority ?? ""))
            {
                TempData["ErrorMessage"] = "Invalid status or priority value.";
                return RedirectToAction("ViewTicket", new { id = TicketId });
            }

            var actor = await _userManager.GetUserAsync(User);
            bool priorityChanged = !string.Equals(ticket.Priority, Priority, StringComparison.OrdinalIgnoreCase);
            string? previousStatus = ticket.Status;
            DateTime? previousResolvedAt = ticket.ResolvedAt;
            DateTime? previousClosedAt = ticket.ClosedAt;

            ticket.Priority = Priority;
            ticket.AssignedAgentId = AssignedAgentId;
            _ticketService.ApplyStatusTransition(ticket, Status!, previousStatus, previousResolvedAt, previousClosedAt);

            // Recalculate SLA DueDate from original CreatedAt when priority changes
            if (priorityChanged || !ticket.DueDate.HasValue)
            {
                ticket.DueDate = _ticketService.CalculateDueDate(Priority, ticket.CreatedAt);
            }

            ClearTicketNavigationProperties(ticket);

            await _ticketService.UpdateTicketAsync(ticket);

            await BroadcastTicketUpdateAsync(ticket);
            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Updated",
                $"Status: {ticket.Status} • Priority: {ticket.Priority}",
                "info",
                excludeUserId: actor?.Id);

            TempData["SuccessMessage"] = "Ticket properties updated successfully.";

            return RedirectToAction("ViewTicket", new { id = TicketId });
        }

        private async Task BroadcastTicketUpdateAsync(Ticket ticket)
        {
            await _hubContext.Clients.Groups(TicketHub.PublicGroupName(ticket.Id), TicketHub.StaffGroupName(ticket.Id))
                .SendAsync("ReceiveTicketUpdate", new
                {
                    ticketId = ticket.Id,
                    status = ticket.Status,
                    priority = ticket.Priority
                });
        }

        private async Task NotifyTicketPartiesAsync(
            Ticket ticket,
            string title,
            string message,
            string level,
            bool notifyStaffAlerts = false,
            int? excludeUserId = null)
        {
            var notification = new
            {
                ticketId = ticket.Id,
                title,
                message,
                level
            };

            if (ticket.RequesterId.HasValue && ticket.RequesterId.Value != excludeUserId)
            {
                await _hubContext.Clients.Group(TicketHub.UserGroupName(ticket.RequesterId.Value))
                    .SendAsync("ReceiveToastNotification", notification);
            }

            if (ticket.AssignedAgentId.HasValue &&
                ticket.AssignedAgentId.Value != excludeUserId &&
                ticket.AssignedAgentId != ticket.RequesterId)
            {
                await _hubContext.Clients.Group(TicketHub.UserGroupName(ticket.AssignedAgentId.Value))
                    .SendAsync("ReceiveToastNotification", notification);
            }

            if (notifyStaffAlerts)
            {
                await _hubContext.Clients.Group(TicketHub.StaffAlertsGroup)
                    .SendAsync("ReceiveToastNotification", notification);
            }
        }

        private static void ClearTicketNavigationProperties(Ticket ticket)
        {
            ticket.Requester = null!;
            ticket.AssignedAgent = null!;
            ticket.Category = null!;
            ticket.Comments = null!;
            ticket.Attachments = null!;
        }

        private void ClearTicketModelState()
        {
            ModelState.Remove("Category");
            ModelState.Remove("Requester");
            ModelState.Remove("AssignedAgent");
            ModelState.Remove("Comments");
            ModelState.Remove("Attachments");
        }

        private async Task PopulateDropdownsAsync(Ticket? ticket = null)
        {
            var supportStaff = await _ticketService.GetSupportStaffAsync();
            var allUsers = await _ticketService.GetAllUsersAsync();

            ViewData["AgentList"] = new SelectList(supportStaff.Select(u => new { u.Id, u.Email }), "Id", "Email", ticket?.AssignedAgentId);
            ViewData["RequesterList"] = new SelectList(allUsers.Select(u => new { u.Id, u.Email }), "Id", "Email", ticket?.RequesterId);

            var categories = _categoryService.GetAllCategories().Select(c => new { c.Id, c.Name }).ToList();
            ViewData["CategoryList"] = new SelectList(categories, "Id", "Name", ticket?.CategoryId);
        }

        private void SetViewDataFilters(string? search, string? status, string? priority)
        {
            ViewData["CurrentFilter"] = search;
            ViewData["StatusFilter"] = status;
            ViewData["PriorityFilter"] = priority;
        }
    }
}