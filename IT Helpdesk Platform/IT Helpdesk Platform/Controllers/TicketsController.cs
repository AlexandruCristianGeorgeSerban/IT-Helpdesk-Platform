using System.Text.Json;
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
        private readonly IDepartmentService _departmentService;
        private readonly UserManager<User> _userManager;
        private readonly IRecommendationService _recommendationService;
        private readonly ITicketPredictionService _predictionService;
        private readonly IHubContext<TicketHub> _hubContext;
        private readonly IWebHostEnvironment _env;

        public TicketsController(
            ITicketService ticketService,
            ICategoryService categoryService,
            IDepartmentService departmentService,
            UserManager<User> userManager,
            IRecommendationService recommendationService,
            ITicketPredictionService predictionService,
            IHubContext<TicketHub> hubContext,
            IWebHostEnvironment env)
        {
            _ticketService = ticketService;
            _categoryService = categoryService;
            _departmentService = departmentService;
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

                var currentAdmin = await _userManager.GetUserAsync(User);
                await NotifyTicketPartiesAsync(
                    ticket,
                    $"New Ticket #{ticket.Id}",
                    $"{ticket.Title} ({ticket.Priority} priority)",
                    "info",
                    notifyAdminAndUnassigned: true,
                    excludeUserId: currentAdmin?.Id);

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
                    if (existing != null)
                    {
                        ticket.SlaEscalationStage = existing.SlaEscalationStage;
                    }
                    if (existing != null && !string.Equals(existing.Priority, ticket.Priority, StringComparison.OrdinalIgnoreCase))
                    {
                        ticket.DueDate = _ticketService.CalculateDueDate(ticket.Priority, existing.CreatedAt);
                        TicketService.ResetSlaStageIfSafe(ticket);
                    }

                    _ticketService.ApplyStatusTransition(
                        ticket,
                        ticket.Status ?? "Open",
                        existing?.Status,
                        existing?.ResolvedAt,
                        existing?.ClosedAt);

                    string? previousStatus = existing?.Status;
                    string? previousPriority = existing?.Priority;
                    int? previousAgentId = existing?.AssignedAgentId;
                    int? previousCategoryId = existing?.CategoryId;

                    await _ticketService.UpdateTicketAsync(ticket);

                    var actor = await _userManager.GetUserAsync(User);
                    var changes = await BuildTicketChangeSummaryAsync(previousStatus, ticket.Status, previousPriority, ticket.Priority, previousAgentId, ticket.AssignedAgentId, previousCategoryId, ticket.CategoryId);
                    if (changes.Count > 0 && actor != null)
                    {
                        await AddAndBroadcastSystemCommentAsync(ticket.Id, actor, $"Ticket updated by {actor.FirstName} {actor.LastName}: {string.Join("; ", changes)}.");
                    }

                    await BroadcastTicketUpdateAsync(ticket);
                    await NotifyTicketPartiesAsync(
                        ticket,
                        $"Ticket #{ticket.Id} Updated",
                        $"Status: {ticket.Status} • Priority: {ticket.Priority}",
                        "info",
                        excludeUserId: actor?.Id);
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
            await PopulateCategoryAndDepartmentAsync();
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
                    await PopulateCategoryAndDepartmentAsync(model.CategoryId, model.DepartmentId);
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

                await _ticketService.CreateTicketAsync(ticket, isUserSubmission: true, targetDepartmentId: model.DepartmentId);

                await _ticketService.ProcessAttachmentsAsync(ticket.Id, Request.Form.Files);

                await NotifyTicketPartiesAsync(
                    ticket,
                    $"New Ticket #{ticket.Id}",
                    $"{ticket.Title} ({ticket.Priority} priority)",
                    "info",
                    notifyAdminAndUnassigned: true,
                    excludeUserId: currentUser?.Id);

                TempData["SuccessMessage"] = $"Ticket #{ticket.Id} submitted and assigned successfully.";
                return RedirectToAction(nameof(ViewTicket), new { id = ticket.Id });
            }
            await PopulateCategoryAndDepartmentAsync(model.CategoryId, model.DepartmentId);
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
        public async Task<JsonResult> GetLeastLoadedAgent(int? categoryId, int? departmentId = null)
        {
            var agent = await _ticketService.GetLeastLoadedAgentAsync(categoryId, departmentId);
            if (agent == null) return Json(new { success = false });

            int workload = await _ticketService.CalculateAgentWorkloadScoreAsync(agent.Id);
            return Json(new
            {
                success = true,
                agentId = agent.Id,
                agentName = $"{agent.FirstName} {agent.LastName}",
                departmentId = agent.DepartmentId,
                departmentName = agent.Department?.Name ?? "Support",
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

            var supportStaff = (await _ticketService.GetSupportStaffAsync()).ToList();
            var workloads = await _ticketService.GetStaffWorkloadScoresAsync();

            static List<StaffDepartmentGroup> BuildRoleGroups(
                IEnumerable<User> users,
                string roleName,
                string defaultDepartment,
                Dictionary<int, int> scores)
            {
                return users
                    .Where(u => string.Equals(u.Role, roleName, StringComparison.OrdinalIgnoreCase))
                    .Select(u =>
                    {
                        int load = scores.GetValueOrDefault(u.Id, 0);
                        string tier = load <= 3 ? "Low" : (load <= 6 ? "Medium" : "High");
                        string deptName = u.Department?.Name ?? defaultDepartment;
                        string fullName = $"{u.FirstName} {u.LastName}".Trim();
                        return new StaffMemberOption(u.Id, u.DepartmentId, deptName, fullName, load, tier);
                    })
                    .GroupBy(m => m.DepartmentName, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new StaffDepartmentGroup(
                        g.Key,
                        g.OrderBy(m => m.LoadPoints).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList()))
                    .ToList();
            }

            ViewBag.SupportAgentGroups = BuildRoleGroups(supportStaff, "Agent", "Support", workloads);
            ViewBag.AdministratorGroups = BuildRoleGroups(supportStaff, "Admin", "Administration", workloads);

            ViewBag.StaffWorkloads = workloads;
            if (ticket.AssignedAgentId.HasValue)
            {
                ViewBag.CurrentAgentLoad = workloads.GetValueOrDefault(ticket.AssignedAgentId.Value, 0);
            }

            var supportDepts = await GetSupportDepartmentsAsync();
            var (resolvedDeptId, resolvedDeptName) = ResolveSupportDepartment(ticket, supportDepts);
            await PopulateCategoryAndDepartmentAsync(ticket.CategoryId, resolvedDeptId);
            ViewBag.CurrentSupportDepartment = resolvedDeptName;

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

        [HttpGet]
        public async Task<IActionResult> GetTicketLiveState(int id, int? afterCommentId = null)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(id);
            if (ticket == null) return NotFound();

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return Challenge();

            bool isStaff = currentUser.Role == "Admin" || currentUser.Role == "Agent";
            if (!isStaff && ticket.RequesterId != currentUser.Id)
            {
                return Forbid();
            }

            var supportDepts = await GetSupportDepartmentsAsync();
            var (resolvedDeptId, resolvedDeptName) = ResolveSupportDepartment(ticket, supportDepts);
            var slaBadge = SlaStatusHelper.GetBadgeInfo(ticket);

            int? assignedAgentLoad = null;
            if (isStaff && ticket.AssignedAgentId.HasValue)
            {
                assignedAgentLoad = await _ticketService.CalculateAgentWorkloadScoreAsync(ticket.AssignedAgentId.Value);
            }

            var missedComments = (ticket.Comments ?? Enumerable.Empty<Comment>())
                .Where(c => (isStaff || !c.IsInternal) && (!afterCommentId.HasValue || c.Id > afterCommentId.Value))
                .OrderBy(c => c.CreatedAt)
                .Select(c => BuildCommentPayload(c, c.User, MapAttachmentDtos(c.Attachments)))
                .ToList();

            bool isResolvedOrClosed = string.Equals(ticket.Status, "Resolved", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(ticket.Status, "Closed", StringComparison.OrdinalIgnoreCase);

            return Json(new
            {
                ticketId = ticket.Id,
                status = ticket.Status ?? "Open",
                priority = ticket.Priority ?? "Medium",
                isResolvedOrClosed,
                categoryId = ticket.CategoryId,
                categoryName = ticket.Category?.Name ?? "N/A",
                supportDepartmentId = resolvedDeptId,
                supportDepartment = resolvedDeptName,
                assignedAgentId = ticket.AssignedAgentId,
                assignedAgentName = ticket.AssignedAgent != null
                    ? $"{ticket.AssignedAgent.FirstName} {ticket.AssignedAgent.LastName}"
                    : "Unassigned",
                assignedAgentLoad,
                dueDateText = ticket.DueDate?.ToString("MMM dd, yyyy, HH:mm"),
                resolvedAtText = ticket.ResolvedAt?.ToString("MMM dd, yyyy, HH:mm"),
                closedAtText = ticket.ClosedAt?.ToString("MMM dd, yyyy, HH:mm"),
                satisfactionRating = ticket.SatisfactionRating,
                feedbackComment = ticket.FeedbackComment,
                slaBadge,
                comments = missedComments
            });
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

            var attachmentDtos = MapAttachmentDtos(uploadedAttachments);

            var payload = BuildCommentPayload(comment, user, attachmentDtos);

            if (finalIsInternal)
            {
                await _hubContext.Clients.Group(TicketHub.StaffGroupName(ticketId))
                    .SendAsync("ReceiveComment", payload);
            }
            else
            {
                await _hubContext.Clients.Groups(TicketHub.PublicGroupName(ticketId), TicketHub.StaffGroupName(ticketId))
                    .SendAsync("ReceiveComment", payload);

                string textPreview = comment.Text ?? "";
                string userDisplay = $"{(user.FirstName ?? "")} {(user.LastName ?? "")}".Trim();
                var preview = textPreview.Length > 80 ? textPreview[..80] + "..." : textPreview;
                await NotifyTicketPartiesAsync(
                    ticket,
                    $"New Reply on #{ticketId}",
                    $"{userDisplay}: {preview}",
                    "primary",
                    notifyAdminAndUnassigned: false,
                    excludeUserId: user.Id);
            }

            return Json(payload);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CloseWithFeedback(int ticketId, int? satisfactionRating, string? feedbackComment, bool markAsResolved = false)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(ticketId);
            if (ticket == null) return NotFound();

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Challenge();

            if (ticket.RequesterId != user.Id)
            {
                return Forbid();
            }

            if (satisfactionRating.HasValue && (satisfactionRating.Value < 1 || satisfactionRating.Value > 5))
            {
                if (IsAjaxRequest())
                {
                    return Json(new { success = false, message = "Satisfaction rating must be between 1 and 5 stars." });
                }
                TempData["ErrorMessage"] = "Satisfaction rating must be between 1 and 5 stars.";
                return RedirectToAction("ViewTicket", new { id = ticketId });
            }

            string? prevStatus = ticket.Status;
            DateTime? prevResolvedAt = ticket.ResolvedAt;
            DateTime? prevClosedAt = ticket.ClosedAt;

            if (markAsResolved && !prevResolvedAt.HasValue)
            {
                _ticketService.ApplyStatusTransition(ticket, "Resolved", prevStatus, prevResolvedAt, prevClosedAt);
                prevStatus = ticket.Status;
                prevResolvedAt = ticket.ResolvedAt;
            }

            _ticketService.ApplyStatusTransition(ticket, "Closed", prevStatus, prevResolvedAt, prevClosedAt);
            ticket.SatisfactionRating = satisfactionRating;
            ticket.FeedbackComment = string.IsNullOrWhiteSpace(feedbackComment) ? null : feedbackComment.Trim();

            ClearTicketNavigationProperties(ticket);
            await _ticketService.UpdateTicketAsync(ticket);

            string csatLog = ticket.ResolvedAt.HasValue
                ? (satisfactionRating.HasValue
                    ? $"Ticket marked resolved and closed by {user.FirstName} {user.LastName} with CSAT rating {satisfactionRating.Value}/5."
                    : $"Ticket marked resolved and closed by {user.FirstName} {user.LastName}.")
                : (satisfactionRating.HasValue
                    ? $"Ticket closed by {user.FirstName} {user.LastName} with CSAT rating {satisfactionRating.Value}/5."
                    : $"Ticket closed by {user.FirstName} {user.LastName}.");
            await AddAndBroadcastSystemCommentAsync(ticket.Id, user, csatLog);

            await BroadcastTicketUpdateAsync(ticket);
            string notifyMessage = ticket.ResolvedAt.HasValue
                ? (satisfactionRating.HasValue
                    ? $"Requester marked ticket resolved & closed (CSAT: {satisfactionRating}/5)."
                    : "Requester marked ticket as resolved and closed it.")
                : (satisfactionRating.HasValue
                    ? $"Requester closed ticket (CSAT: {satisfactionRating}/5)."
                    : "Requester closed the ticket.");

            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Closed",
                notifyMessage,
                "success",
                excludeUserId: user.Id);

            string successMsg = satisfactionRating.HasValue
                ? "Ticket closed. Thank you for your feedback!"
                : "Ticket closed successfully.";

            if (IsAjaxRequest())
            {
                return Json(new { success = true, ticketId = ticket.Id, status = ticket.Status, message = successMsg });
            }

            TempData["SuccessMessage"] = successMsg;
            return RedirectToAction("ViewTicket", new { id = ticketId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReopenTicket(int ticketId, string? returnTo = null)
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
            if (ticket.SlaEscalationStage != 0)
            {
                TicketService.ResetSlaStageIfSafe(ticket);
            }

            ClearTicketNavigationProperties(ticket);
            await _ticketService.UpdateTicketAsync(ticket);

            await AddAndBroadcastSystemCommentAsync(ticket.Id, user, $"Ticket reopened by {user.FirstName} {user.LastName}. Status reverted to {targetStatus}.");

            await BroadcastTicketUpdateAsync(ticket);
            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Reopened",
                $"Ticket status reverted to {targetStatus}.",
                "warning",
                notifyAdminAndUnassigned: true,
                excludeUserId: user.Id);

            string successMsg = $"Ticket reopened ({targetStatus}).";
            if (IsAjaxRequest())
            {
                return Json(new { success = true, ticketId = ticket.Id, status = ticket.Status, message = successMsg });
            }

            TempData["SuccessMessage"] = successMsg;
            if (string.Equals(returnTo, "Details", StringComparison.OrdinalIgnoreCase) && User.IsInRole("Admin"))
            {
                return RedirectToAction(nameof(Details), new { id = ticketId });
            }
            return RedirectToAction("ViewTicket", new { id = ticketId });
        }

        [HttpPost]
        [Authorize(Roles = "Admin, Agent")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateTicketStatus(int TicketId, string Status, string Priority, int? AssignedAgentId, int? CategoryId = null, int? DepartmentId = null, string? returnTo = null)
        {
            var ticket = await _ticketService.GetTicketDetailsAsync(TicketId);
            if (ticket == null) return NotFound();

            if (!ValidStatuses.Contains(Status ?? "") || !ValidPriorities.Contains(Priority ?? ""))
            {
                if (IsAjaxRequest())
                {
                    return Json(new { success = false, message = "Invalid status or priority value." });
                }
                TempData["ErrorMessage"] = "Invalid status or priority value.";
                if (string.Equals(returnTo, "Details", StringComparison.OrdinalIgnoreCase) && User.IsInRole("Admin"))
                {
                    return RedirectToAction(nameof(Details), new { id = TicketId });
                }
                return RedirectToAction("ViewTicket", new { id = TicketId });
            }

            var actor = await _userManager.GetUserAsync(User);
            bool priorityChanged = !string.Equals(ticket.Priority, Priority, StringComparison.OrdinalIgnoreCase);
            string? previousStatus = ticket.Status;
            string? previousPriority = ticket.Priority;
            int? previousAgentId = ticket.AssignedAgentId;
            int? previousCategoryId = ticket.CategoryId;
            DateTime? previousResolvedAt = ticket.ResolvedAt;
            DateTime? previousClosedAt = ticket.ClosedAt;

            if (CategoryId.HasValue && CategoryId.Value > 0)
            {
                ticket.CategoryId = CategoryId.Value;
            }

            var supportDepts = await GetSupportDepartmentsAsync();
            var (prevDeptId, _) = ResolveSupportDepartment(ticket, supportDepts);

            ticket.Priority = Priority;
            if (DepartmentId.HasValue && DepartmentId != prevDeptId && (!AssignedAgentId.HasValue || AssignedAgentId.Value == 0))
            {
                var autoAgent = await _ticketService.GetLeastLoadedAgentAsync(ticket.CategoryId, DepartmentId.Value);
                ticket.AssignedAgentId = autoAgent?.Id;
            }
            else
            {
                ticket.AssignedAgentId = AssignedAgentId;
            }

            _ticketService.ApplyStatusTransition(ticket, Status!, previousStatus, previousResolvedAt, previousClosedAt);

            // Recalculate SLA DueDate from original CreatedAt when priority changes
            if (priorityChanged || !ticket.DueDate.HasValue)
            {
                ticket.DueDate = _ticketService.CalculateDueDate(Priority, ticket.CreatedAt);
                TicketService.ResetSlaStageIfSafe(ticket);
            }

            ClearTicketNavigationProperties(ticket);

            await _ticketService.UpdateTicketAsync(ticket);

            var changes = await BuildTicketChangeSummaryAsync(previousStatus, ticket.Status, previousPriority, ticket.Priority, previousAgentId, ticket.AssignedAgentId, previousCategoryId, ticket.CategoryId);
            if (changes.Count > 0 && actor != null)
            {
                await AddAndBroadcastSystemCommentAsync(ticket.Id, actor, $"Ticket updated by {actor.FirstName} {actor.LastName}: {string.Join("; ", changes)}.");
            }

            await BroadcastTicketUpdateAsync(ticket);
            await NotifyTicketPartiesAsync(
                ticket,
                $"Ticket #{ticket.Id} Updated",
                $"Status: {ticket.Status} • Priority: {ticket.Priority}",
                "info",
                excludeUserId: actor?.Id);

            const string successMsg = "Ticket properties updated successfully.";
            if (IsAjaxRequest())
            {
                return Json(new { success = true, ticketId = ticket.Id, status = ticket.Status, message = successMsg });
            }

            TempData["SuccessMessage"] = successMsg;
            if (string.Equals(returnTo, "Details", StringComparison.OrdinalIgnoreCase) && User.IsInRole("Admin"))
            {
                return RedirectToAction(nameof(Details), new { id = TicketId });
            }
            return RedirectToAction("ViewTicket", new { id = TicketId });
        }

        private async Task<List<string>> BuildTicketChangeSummaryAsync(
            string? oldStatus,
            string? newStatus,
            string? oldPriority,
            string? newPriority,
            int? oldAgentId,
            int? newAgentId,
            int? oldCategoryId = null,
            int? newCategoryId = null)
        {
            var changes = new List<string>();
            if (!string.Equals(oldStatus, newStatus, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add($"Status changed from '{oldStatus ?? "None"}' to '{newStatus ?? "None"}'");
            }
            if (!string.Equals(oldPriority, newPriority, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add($"Priority changed from '{oldPriority ?? "None"}' to '{newPriority ?? "None"}'");
            }
            if (oldCategoryId.HasValue && newCategoryId.HasValue && oldCategoryId.Value != newCategoryId.Value)
            {
                var oldCat = _categoryService.GetCategoryById(oldCategoryId.Value)?.Name ?? $"#{oldCategoryId.Value}";
                var newCat = _categoryService.GetCategoryById(newCategoryId.Value)?.Name ?? $"#{newCategoryId.Value}";
                changes.Add($"Category changed from '{oldCat}' to '{newCat}'");
            }
            if (oldAgentId != newAgentId)
            {
                string oldName = "Unassigned";
                string newName = "Unassigned";
                if (oldAgentId.HasValue)
                {
                    var oldAgent = await _userManager.FindByIdAsync(oldAgentId.Value.ToString());
                    if (oldAgent != null) oldName = $"{oldAgent.FirstName} {oldAgent.LastName}".Trim();
                }
                if (newAgentId.HasValue)
                {
                    var newAgent = await _userManager.FindByIdAsync(newAgentId.Value.ToString());
                    if (newAgent != null) newName = $"{newAgent.FirstName} {newAgent.LastName}".Trim();
                }
                changes.Add($"Assigned agent changed from '{oldName}' to '{newName}'");
            }
            return changes;
        }

        private async Task AddAndBroadcastSystemCommentAsync(int ticketId, User actor, string message)
        {
            var text = message.StartsWith("[System]", StringComparison.Ordinal)
                ? message
                : $"[System] {message}";

            var comment = new Comment
            {
                TicketId = ticketId,
                UserId = actor.Id,
                Text = text,
                CreatedAt = DateTime.UtcNow,
                IsInternal = false
            };

            await _ticketService.AddCommentAsync(comment);

            await _hubContext.Clients
                .Groups(TicketHub.PublicGroupName(ticketId), TicketHub.StaffGroupName(ticketId))
                .SendAsync("ReceiveComment", new
                {
                    success = true,
                    commentId = comment.Id,
                    ticketId,
                    userName = "System Notification",
                    date = comment.CreatedAt.ToString("MMM dd, yyyy, HH:mm"),
                    text = comment.Text,
                    role = "System",
                    isSystem = true,
                    isInternal = false,
                    profilePic = "",
                    attachments = Array.Empty<object>()
                });
        }

        private async Task BroadcastTicketUpdateAsync(Ticket ticket, string? assignedAgentName = null)
        {
            if (assignedAgentName == null && ticket.AssignedAgentId.HasValue)
            {
                var agent = await _userManager.FindByIdAsync(ticket.AssignedAgentId.Value.ToString());
                assignedAgentName = agent != null ? $"{agent.FirstName} {agent.LastName}".Trim() : "Unassigned";
            }

            await _hubContext.Clients.Groups(TicketHub.PublicGroupName(ticket.Id), TicketHub.StaffGroupName(ticket.Id))
                .SendAsync("ReceiveTicketUpdate", TicketService.BuildLiveTicketUpdatePayload(ticket, assignedAgentName));
        }

        private async Task NotifyTicketPartiesAsync(
            Ticket ticket,
            string title,
            string message,
            string level,
            bool notifyAdminAndUnassigned = false,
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
                await _hubContext.Clients.Group(TicketHub.UserToastGroupName(ticket.RequesterId.Value))
                    .SendAsync("ReceiveToastNotification", notification);
            }

            if (ticket.AssignedAgentId.HasValue &&
                ticket.AssignedAgentId.Value != excludeUserId &&
                ticket.AssignedAgentId != ticket.RequesterId)
            {
                await _hubContext.Clients.Group(TicketHub.UserToastGroupName(ticket.AssignedAgentId.Value))
                    .SendAsync("ReceiveToastNotification", notification);
            }

            if (notifyAdminAndUnassigned)
            {
                if (ticket.AssignedAgentId.HasValue)
                {
                    await _hubContext.Clients.Group(TicketHub.AdminAlertsGroup)
                        .SendAsync("ReceiveToastNotification", notification);
                }
                else
                {
                    await _hubContext.Clients.Group(TicketHub.StaffAlertsGroup)
                        .SendAsync("ReceiveToastNotification", notification);
                }
            }
        }

        private List<object> MapAttachmentDtos(IEnumerable<Attachment>? attachments)
        {
            if (attachments == null) return new List<object>();

            return attachments.Select(a => (object)new
            {
                id = a.Id,
                fileName = a.FileName,
                url = Url.Action("DownloadAttachment", "Tickets", new { id = a.Id }) ?? $"/Tickets/DownloadAttachment/{a.Id}",
                isImage = TicketService.IsImageFile(a.FileName)
            }).ToList();
        }

        private object BuildCommentPayload(Comment comment, User? author, List<object> attachments)
        {
            bool isSystem = !string.IsNullOrEmpty(comment.Text) &&
                            comment.Text.StartsWith("[System]", StringComparison.Ordinal);

            if (isSystem)
            {
                return new
                {
                    success = true,
                    commentId = comment.Id,
                    ticketId = comment.TicketId,
                    userName = "System Notification",
                    date = comment.CreatedAt.ToString("MMM dd, yyyy, HH:mm"),
                    text = comment.Text ?? "",
                    role = "System",
                    isSystem = true,
                    isInternal = false,
                    profilePic = "",
                    isOwn = false,
                    attachments
                };
            }

            string validProfilePic = "";
            if (!string.IsNullOrEmpty(author?.ProfilePicturePath))
            {
                var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
                string picPath = Path.Combine(webRoot, author.ProfilePicturePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (System.IO.File.Exists(picPath))
                {
                    validProfilePic = author.ProfilePicturePath;
                }
            }

            return new
            {
                success = true,
                commentId = comment.Id,
                ticketId = comment.TicketId,
                userName = $"{(author?.FirstName ?? "")} {(author?.LastName ?? "")}".Trim(),
                date = comment.CreatedAt.ToString("MMM dd, yyyy, HH:mm"),
                text = comment.Text ?? "",
                role = author?.Role ?? "User",
                isSystem = false,
                isInternal = comment.IsInternal,
                profilePic = validProfilePic,
                isOwn = true,
                attachments
            };
        }

        private bool IsAjaxRequest() =>
            string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

        private async Task<List<Department>> GetSupportDepartmentsAsync()
        {
            var allDepts = _departmentService.GetAllDepartments().ToList();
            var staff = await _ticketService.GetSupportStaffAsync();
            var staffDeptIds = staff
                .Where(u => string.Equals(u.Role, "Agent", StringComparison.OrdinalIgnoreCase) && u.DepartmentId > 0)
                .Select(u => u.DepartmentId)
                .ToHashSet();

            var supportDepts = allDepts
                .Where(d => staffDeptIds.Contains(d.Id))
                .OrderBy(d => d.Name)
                .ToList();

            return supportDepts.Any() ? supportDepts : allDepts.OrderBy(d => d.Name).ToList();
        }

        private static (int? DepartmentId, string DepartmentName) ResolveSupportDepartment(Ticket ticket, List<Department> supportDepts)
        {
            if (ticket.AssignedAgent?.Department != null)
            {
                return (ticket.AssignedAgent.DepartmentId, ticket.AssignedAgent.Department.Name ?? "Support");
            }

            string resolvedName = DepartmentMappingHelper.ResolveDepartmentName(
                ticket.Category?.Name,
                supportDepts.Select(d => d.Name ?? ""));
            var matchedDept = supportDepts.FirstOrDefault(d =>
                string.Equals(d.Name, resolvedName, StringComparison.OrdinalIgnoreCase));

            return (matchedDept?.Id, matchedDept?.Name ?? resolvedName);
        }

        private async Task PopulateCategoryAndDepartmentAsync(int? selectedCategoryId = null, int? selectedDepartmentId = null)
        {
            var categories = _categoryService.GetAllCategories().Select(c => new { c.Id, c.Name }).ToList();
            var supportDepts = await GetSupportDepartmentsAsync();

            ViewData["CategoryList"] = new SelectList(categories, "Id", "Name", selectedCategoryId);
            ViewBag.SupportDepartmentList = new SelectList(
                supportDepts.Select(d => new { d.Id, d.Name }),
                "Id",
                "Name",
                selectedDepartmentId);

            var supportDeptNames = supportDepts.Select(d => d.Name ?? "").ToList();
            var categoryToDeptMap = new Dictionary<int, int>();
            foreach (var cat in categories)
            {
                string mappedName = DepartmentMappingHelper.ResolveDepartmentName(cat.Name, supportDeptNames);
                var matchedDept = supportDepts.FirstOrDefault(d =>
                    string.Equals(d.Name, mappedName, StringComparison.OrdinalIgnoreCase));
                if (matchedDept != null)
                {
                    categoryToDeptMap[cat.Id] = matchedDept.Id;
                }
            }

            ViewBag.CategoryDepartmentMapJson = JsonSerializer.Serialize(categoryToDeptMap);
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

            ViewData["AgentList"] = new SelectList(
                supportStaff
                    .OrderBy(u => string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(u => u.Department?.Name ?? "Support")
                    .ThenBy(u => u.FirstName)
                    .Select(u => new
                    {
                        u.Id,
                        Group = $"{(string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase) ? "System Administrators" : "Support Agents")} — {u.Department?.Name ?? "Support"}",
                        Label = $"{u.FirstName} {u.LastName} ({u.Email})"
                    }),
                "Id",
                "Label",
                ticket?.AssignedAgentId,
                "Group");
            ViewData["RequesterList"] = new SelectList(allUsers.Select(u => new { u.Id, u.Email }), "Id", "Email", ticket?.RequesterId);

            await PopulateCategoryAndDepartmentAsync(ticket?.CategoryId, ticket?.AssignedAgent?.DepartmentId);
        }

        private void SetViewDataFilters(string? search, string? status, string? priority)
        {
            ViewData["CurrentFilter"] = search;
            ViewData["StatusFilter"] = status;
            ViewData["PriorityFilter"] = priority;
        }
    }
}