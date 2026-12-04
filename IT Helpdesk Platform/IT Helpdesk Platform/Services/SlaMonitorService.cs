using System.Collections.Concurrent;
using IT_Helpdesk_Platform.Hubs;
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

        // Tracks highest SLA alert stage already processed per ticket: 1 = Approaching, 2 = Breached
        private readonly ConcurrentDictionary<int, int> _handledSlaStage = new();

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
                .ToListAsync(cancellationToken);

            var activeIds = activeTickets.Select(t => t.Id).ToHashSet();
            foreach (var trackedId in _handledSlaStage.Keys)
            {
                if (!activeIds.Contains(trackedId))
                {
                    _handledSlaStage.TryRemove(trackedId, out _);
                }
            }

            foreach (var ticket in activeTickets)
            {
                if (cancellationToken.IsCancellationRequested || !ticket.DueDate.HasValue)
                    break;

                bool isBreached = ticket.DueDate.Value < now;
                bool isApproaching = !isBreached && (ticket.DueDate.Value - now).TotalHours < approachingHours;

                if (!isBreached && !isApproaching)
                {
                    _handledSlaStage.TryRemove(ticket.Id, out _);
                    continue;
                }

                int targetStage = isBreached ? 2 : 1;
                int previousStage = _handledSlaStage.GetValueOrDefault(ticket.Id, 0);
                if (targetStage <= previousStage)
                {
                    continue;
                }

                string oldPriority = ticket.Priority ?? "Medium";
                string nextPriority = EscalatePriorityOneStep(oldPriority);
                bool priorityEscalated = !string.Equals(oldPriority, nextPriority, StringComparison.OrdinalIgnoreCase);

                if (priorityEscalated)
                {
                    ticket.Priority = nextPriority;
                    // Preserve original DueDate (do NOT reset expired or approaching SLA deadlines)
                    wrapper.Ticket.Update(ticket);
                    await wrapper.SaveAsync();

                    await _hubContext.Clients
                        .Groups(TicketHub.PublicGroupName(ticket.Id), TicketHub.StaffGroupName(ticket.Id))
                        .SendAsync("ReceiveTicketUpdate", new
                        {
                            ticketId = ticket.Id,
                            status = ticket.Status,
                            priority = ticket.Priority
                        }, cancellationToken);
                }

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

                // Target the responsible agent + administrators rather than broadcasting to unrelated agents
                if (ticket.AssignedAgentId.HasValue)
                {
                    await _hubContext.Clients
                        .Groups(TicketHub.UserGroupName(ticket.AssignedAgentId.Value), TicketHub.AdminAlertsGroup)
                        .SendAsync("ReceiveToastNotification", alertPayload, cancellationToken);
                }
                else
                {
                    await _hubContext.Clients.Group(TicketHub.StaffAlertsGroup)
                        .SendAsync("ReceiveToastNotification", alertPayload, cancellationToken);
                }

                _handledSlaStage[ticket.Id] = targetStage;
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
