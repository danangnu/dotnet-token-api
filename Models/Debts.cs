using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace dotnet_token_api.Models;

public class Debt
    {
        [Key]
        public int Id { get; set; }

        // Parties
        [Required]
        public int FromUserId { get; set; }

        [Required]
        public int ToUserId { get; set; }

        // Amounts
        [Column(TypeName = "decimal(18,2)")]
        public decimal Amount { get; set; }

        // How much has been repaid/offset so far
        [Column(TypeName = "decimal(18,2)")]
        public decimal PaidAmount { get; set; } = 0m;

        // Store this as a real column so you can filter in SQL (EF will translate).
        // Keep it updated in your service/controller whenever PaidAmount changes.
        public bool IsSettled { get; set; } = false;

        // Metadata
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }

        // Optional note / tag for seeding or UI
        public string? Remarks { get; set; }

        // Navigation
        public User? FromUser { get; set; }
        public User? ToUser { get; set; }
        public ICollection<DebtActivity> Activities { get; set; } = new List<DebtActivity>();

        // Convenience (not mapped to DB)
        [NotMapped]
        public decimal Remaining => Math.Max(0m, Amount - PaidAmount);
    }

