using System.ComponentModel.DataAnnotations;

namespace IT_Helpdesk_Platform.Models
{
    public class SubmitTicketViewModel
    {
        [Required(ErrorMessage = "Please provide a title.")]
        [StringLength(200)]
        public string Title { get; set; } = default!;

        // Nullable so users can leave Category unselected and let ML.NET auto-detect server-side
        public int? CategoryId { get; set; }

        public int? DepartmentId { get; set; }

        [Required]
        public string Priority { get; set; } = "Auto";

        [Required(ErrorMessage = "Please provide a description.")]
        public string Description { get; set; } = default!;
    }
}