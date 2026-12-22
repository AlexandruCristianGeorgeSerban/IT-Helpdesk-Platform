using IT_Helpdesk_Platform.Hubs;
using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IT_Helpdesk_Platform.Services
{
    /// <summary>
    /// Periodic background worker monitoring active ticket SLA deadlines and escalating priority without altering expired DueDates.
    /// </summary>
    public class SlaMonitorService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IHubContext<TicketHub> _hubContext;
        private readonly IConfiguration _configuration;
        private readonly ILogger<SlaMonitorService> _logger;

        public SlaMonitorService(
            IServiceScopeFactory scopeFactory,
            IHubContext<TicketHub> hubContext,
            IConfiguration configuration,
            ILogger<SlaMonitorService> logger)
        {
            _scopeFactory = scopeFactory;
            _hubContext = hubContext;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            int intervalSeconds = Math.Max(10, _configuration.GetValue<int?>("SlaMonitor:CheckIntervalSeconds") ?? 60);

            // Brief initial delay so app startup/seeding finishes cleanly
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
            do
            {
                try
                {
                    await CheckAndEscalateSlaAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during background SLA monitoring cycle.");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }

        public async Task<int> CheckAndEscalateSlaAsync(CancellationToken cancellationToken = default)
        {
            double approachingHours = _configuration.GetValue<double?>("SlaMonitor:ApproachingThresholdHours") ?? 4.0;
            var now = DateTime.UtcNow;
            int processedCount = 0;

            using var scope = _scopeFactory.CreateScope();
            var wrapper = scope.ServiceProvider.GetRequiredService<IRepositoryWrapper>();

            var activeTickets = await wrapper.Ticket
                .FindByCondition(t => t.DueDate.HasValue &&
                                      t.Status != null &&
                                      t.Status.ToLower() != "resolved" &&
                                      t.Status.ToLower() != "closed")
                .Include(t => t.AssignedAgent)
                .ToListAsync(cancellationToken);

            var systemUser = await wrapper.User
                .FindByCondition(u => u.Role == "Admin")
                .OrderBy(u => u.Id)
                .FirstOrDefaultAsync(cancellationToken);

            foreach (var ticket in activeTickets)
            {
                if (cancellationToken.IsCancellationRequested || !ticket.DueDate.HasValue)
                    break;

                bool isBreached = ticket.DueDate.Value < now;
                bool isApproaching = !isBreached && (ticket.DueDate.Value - now).TotalHours < approachingHours;

                if (!isBreached && !isApproaching)
                {
                    if (ticket.SlaEscalationStage != 0)
                    {
                        ticket.SlaEscalationStage = 0;
                        ticket.AssignedAgent = null;
                        wrapper.Ticket.Update(ticket);
                        await wrapper.SaveAsync();
                    }
                    continue;
                }

                int targetStage = isBreached ? 2 : 1;
                if (targetStage <= ticket.SlaEscalationStage)
                {
                    continue;
                }

                string oldPriority = ticket.Priority ?? "Medium";
                string nextPriority = EscalatePriorityOneStep(oldPriority);
                bool priorityEscalated = !string.Equals(oldPriority, nextPriority, StringComparison.OrdinalIgnoreCase);
                string assignedAgentName = ticket.AssignedAgent != null
                    ? $"{ticket.AssignedAgent.FirstName} {ticket.AssignedAgent.LastName}".Trim()
                    : "Unassigned";

                ticket.SlaEscalationStage = targetStage;
                if (priorityEscalated)
                {
                    ticket.Priority = nextPriority;
                }

                // Clear navigation property so EF Core doesn't attempt to re-attach duplicate User instances across tickets
                ticket.AssignedAgent = null;
                // Preserve original DueDate (do NOT reset expired or approaching SLA deadlines)
                wrapper.Ticket.Update(ticket);

                string systemText = isBreached
                    ? (priorityEscalated
                        ? $"[System] SLA Breached: Priority auto-escalated from {oldPriority} to {nextPriority}."
                        : $"[System] SLA Breached: Priority remains {oldPriority}.")
                    : (priorityEscalated
                        ? $"[System] Approaching SLA (< {approachingHours:0.#}h remaining): Priority auto-escalated from {oldPriority} to {nextPriority}."
                        : $"[System] Approaching SLA (< {approachingHours:0.#}h remaining): Priority remains {oldPriority}.");

                int systemAuthorId = systemUser?.Id ?? ticket.AssignedAgentId ?? ticket.RequesterId ?? 0;
                Comment? systemComment = null;
                if (systemAuthorId > 0)
                {
                    systemComment = new Comment
                    {
                        TicketId = ticket.Id,
                        UserId = systemAuthorId,
                        Text = systemText,
                        CreatedAt = now,
                        IsInternal = false
                    };
                    wrapper.Comment.Create(systemComment);
                }

                await wrapper.SaveAsync();

                if (systemComment != null)
                {
                    await _hubContext.Clients
                        .Groups(TicketHub.PublicGroupName(ticket.Id), TicketHub.StaffGroupName(ticket.Id))
                        .SendAsync("ReceiveComment", new
                        {
                            success = true,
                            commentId = systemComment.Id,
                            ticketId = ticket.Id,
                            userName = "System Notification",
                            date = systemComment.CreatedAt.ToString("MMM dd, yyyy, HH:mm"),
                            text = systemComment.Text,
                            role = "System",
                            isSystem = true,
                            isInternal = false,
                            profilePic = "",
                            attachments = Array.Empty<object>()
                        }, cancellationToken);
                }

                await _hubContext.Clients
                    .Groups(TicketHub.PublicGroupName(ticket.Id), TicketHub.StaffGroupName(ticket.Id))
                    .SendAsync("ReceiveTicketUpdate",
                        TicketService.BuildLiveTicketUpdatePayload(ticket, assignedAgentName),
                        cancellationToken);

                string alertTitle = isBreached
                    ? $"SLA Breached — Ticket #{ticket.Id}"
                    : $"Approaching SLA — Ticket #{ticket.Id}";

                string escalationSuffix = priorityEscalated
                    ? $" Priority auto-escalated from {oldPriority} to {nextPriority}."
                    : $" Priority remains {oldPriority}.";

                string alertMessage = $"{ticket.Title}.{escalationSuffix}";

                var alertPayload = new
                {
                    ticketId = ticket.Id,
                    title = alertTitle,
                    message = alertMessage,
                    level = isBreached ? "danger" : "warning"
                };

                // Target the responsible agent (honoring PushNotificationsEnabled) + administrators rather than broadcasting to unrelated agents
                if (ticket.AssignedAgentId.HasValue)
                {
                    await _hubContext.Clients
                        .Groups(TicketHub.UserToastGroupName(ticket.AssignedAgentId.Value), TicketHub.AdminAlertsGroup)
                        .SendAsync("ReceiveToastNotification", alertPayload, cancellationToken);
                }
                else
                {
                    await _hubContext.Clients.Group(TicketHub.StaffAlertsGroup)
                        .SendAsync("ReceiveToastNotification", alertPayload, cancellationToken);
                }

                processedCount++;

                _logger.LogInformation(
                    "SLA Monitor: Ticket #{TicketId} stage={Stage}, priority={OldPriority}->{NewPriority}",
                    ticket.Id, isBreached ? "Breached" : "Approaching", oldPriority, nextPriority);
            }

            return processedCount;
        }

        public static string EscalatePriorityOneStep(string? currentPriority) =>
            (currentPriority ?? "").ToLowerInvariant() switch
            {
                "low" => "Medium",
                "medium" => "High",
                "high" => "Critical",
                "critical" => "Critical",
                _ => "High"
            };
    }
}
