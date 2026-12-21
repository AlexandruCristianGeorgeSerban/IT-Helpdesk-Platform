using IT_Helpdesk_Platform.Models;

namespace IT_Helpdesk_Platform.Services
{
    public sealed record SlaBadgeInfo(string Text, string CssClass, string IconClass, string Tooltip);

    /// <summary>
    /// Computes uniform SLA badge status, styling, and tooltip text shared across Razor views and live JSON endpoints.
    /// </summary>
    public static class SlaStatusHelper
    {
        public static SlaBadgeInfo? GetBadgeInfo(Ticket ticket)
        {
            if (!ticket.DueDate.HasValue)
            {
                return null;
            }

            bool isResolvedStatus = string.Equals(ticket.Status, "Resolved", StringComparison.OrdinalIgnoreCase);
            bool isClosedStatus = string.Equals(ticket.Status, "Closed", StringComparison.OrdinalIgnoreCase);
            bool isCompleted = isResolvedStatus || isClosedStatus;

            DateTime? effectiveCompletionTime = ticket.ResolvedAt ?? (isClosedStatus ? ticket.ClosedAt : null);

            bool isOverdue = isCompleted
                ? (effectiveCompletionTime.HasValue && effectiveCompletionTime.Value > ticket.DueDate.Value)
                : DateTime.UtcNow > ticket.DueDate.Value;

            bool isApproaching = !isCompleted && !isOverdue && (ticket.DueDate.Value - DateTime.UtcNow).TotalHours < 4;

            if (isCompleted)
            {
                bool closedWithoutResolution = isClosedStatus && !ticket.ResolvedAt.HasValue;
                if (closedWithoutResolution)
                {
                    string closedSuffix = ticket.ClosedAt.HasValue
                        ? $" ({ticket.ClosedAt.Value:dd MMM, HH:mm})"
                        : string.Empty;

                    return isOverdue
                        ? new SlaBadgeInfo(
                            "SLA Breached (Closed Late)",
                            "bg-danger-subtle text-danger border border-danger-subtle",
                            "bi-exclamation-triangle-fill",
                            $"Closed after SLA deadline{closedSuffix}")
                        : new SlaBadgeInfo(
                            "Closed (Within SLA)",
                            "bg-secondary-subtle text-secondary border border-secondary-subtle",
                            "bi-archive-fill",
                            $"Closed without resolution within SLA window{closedSuffix}");
                }

                string resolvedSuffix = ticket.ResolvedAt.HasValue
                    ? $" ({ticket.ResolvedAt.Value:dd MMM, HH:mm})"
                    : string.Empty;

                return isOverdue
                    ? new SlaBadgeInfo(
                        "SLA Breached (Late)",
                        "bg-danger-subtle text-danger border border-danger-subtle",
                        "bi-exclamation-triangle-fill",
                        $"Resolved after SLA deadline{resolvedSuffix}")
                    : new SlaBadgeInfo(
                        "SLA Met",
                        "bg-success-subtle text-success border border-success-subtle",
                        "bi-check-all",
                        $"Resolved within SLA window{resolvedSuffix}");
            }

            if (isOverdue)
            {
                return new SlaBadgeInfo(
                    "SLA Breached",
                    "bg-danger",
                    "bi-exclamation-triangle-fill",
                    "Active ticket exceeded SLA deadline");
            }

            if (isApproaching)
            {
                return new SlaBadgeInfo(
                    "Approaching SLA (< 4h)",
                    "bg-warning text-dark",
                    "bi-clock-history",
                    "Deadline approaching within 4 hours");
            }

            return new SlaBadgeInfo(
                "SLA On Track",
                "bg-info-subtle text-info border border-info-subtle",
                "bi-shield-check",
                "Within SLA resolution window");
        }
    }
}
