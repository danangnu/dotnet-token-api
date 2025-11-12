using dotnet_token_api.Models;
using Microsoft.EntityFrameworkCore;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options) { }

    public DbSet<User> Users { get; set; } = null!;
    public DbSet<Token> Tokens { get; set; } = null!;
    public DbSet<Debt> Debts { get; set; } = null!;
    public DbSet<DebtActivity> DebtActivities { get; set; } = null!;

    /// <summary>
    /// Static data seeded via EF migrations (HasData).
    /// Good for fixed users/roles and a couple tokens.
    /// </summary>
    public static void Seed(ModelBuilder modelBuilder)
    {
        // ---- Fixed users (stable IDs for HasData) ----
        var users = new[]
        {
            new User { Id = 1, Username = "admin",   Name = "Administrator", Email = "admin@example.com",   Role = "Admin",   PasswordHash = BCrypt.Net.BCrypt.HashPassword("Admin123!") },
            new User { Id = 2, Username = "manager", Name = "Manager One",   Email = "manager@example.com", Role = "Manager", PasswordHash = BCrypt.Net.BCrypt.HashPassword("Manager123!") },
            new User { Id = 3, Username = "auditor", Name = "Auditor Jane",  Email = "auditor@example.com", Role = "Auditor", PasswordHash = BCrypt.Net.BCrypt.HashPassword("Auditor123!") },

            new User { Id = 4, Username = "user1", Name = "Alice Smith",    Email = "alice@example.com",   Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 5, Username = "user2", Name = "Bob Johnson",    Email = "bob@example.com",     Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 6, Username = "user3", Name = "Charlie Brown",  Email = "charlie@example.com", Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 7, Username = "user4", Name = "Diana Prince",   Email = "diana@example.com",   Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 8, Username = "user5", Name = "Ethan Hunt",     Email = "ethan@example.com",   Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 9, Username = "user6", Name = "Fiona Apple",    Email = "fiona@example.com",   Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") },
            new User { Id = 10, Username = "user7", Name = "George Miller", Email = "george@example.com",  Role = "User", PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!") }
        };
        modelBuilder.Entity<User>().HasData(users);

        // ---- A couple of baseline tokens for demo ----
        modelBuilder.Entity<Token>().HasData(
            new Token
            {
                Id = 1,
                IssuerId = 4, IssuerUsername = "user1",
                RecipientId = 5, RecipientUsername = "user2", RecipientName = "Bob Johnson",
                Amount = 50, Status = "accepted",
                Remarks = "Welcome credit",
                IssuedAt = DateTime.UtcNow.AddDays(-3),
                ExpirationDate = DateTime.UtcNow.AddDays(30)
            },
            new Token
            {
                Id = 2,
                IssuerId = 5, IssuerUsername = "user2",
                RecipientId = 6, RecipientUsername = "user3", RecipientName = "Charlie Brown",
                Amount = 75, Status = "pending",
                Remarks = "Project advance",
                IssuedAt = DateTime.UtcNow.AddDays(-1),
                ExpirationDate = DateTime.UtcNow.AddDays(45)
            }
        );
    }

    /// <summary>
    /// (Optional) Generate additional demo users at runtime (NOT HasData).
    /// Call once at startup before seeding debts/tokens if you need a large graph.
    /// </summary>
    public static void EnsureDemoUsers(AppDbContext context, int totalUsers = 40)
    {
        var existing = context.Users.Count();
        if (existing >= totalUsers) return;

        var toCreate = totalUsers - existing;
        var startIndex = existing + 1;

        var list = new List<User>();
        for (int i = 0; i < toCreate; i++)
        {
            var idx = startIndex + i;
            list.Add(new User
            {
                Username = $"user{idx}",
                Name = $"Demo User {idx}",
                Email = $"user{idx}@example.com",
                Role = "User",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("User123!")
            });
        }

        context.Users.AddRange(list);
        context.SaveChanges();
    }

    /// <summary>
    /// Runtime seed for tokens to simulate trading/transfer behavior.
    /// </summary>
    public static void SeedTokens(AppDbContext context, int tokenCount = 120)
    {
        if (context.Tokens.Count() > 40) return;

        var users = context.Users.ToList();
        if (users.Count < 8) return;

        var rnd = new Random();
        var now = DateTime.UtcNow;

        var tokens = new List<Token>();
        for (int i = 0; i < tokenCount; i++)
        {
            var issuer = users[rnd.Next(users.Count)];
            var recipient = users[rnd.Next(users.Count)];
            if (issuer.Id == recipient.Id) continue;

            var status = (i % 5 == 0) ? "declined"
                       : (i % 3 == 0) ? "pending"
                       : "accepted";

            tokens.Add(new Token
            {
                IssuerId = issuer.Id,
                IssuerUsername = issuer.Username!,
                RecipientId = recipient.Id,
                RecipientUsername = recipient.Username!,
                RecipientName = recipient.Name,
                Amount = rnd.Next(10, 400),
                Status = status,
                Remarks = "Auto-seeded demo token",
                IssuedAt = now.AddMinutes(-rnd.Next(10, 20_000)),
                ExpirationDate = now.AddDays(rnd.Next(15, 120))
            });
        }

        context.Tokens.AddRange(tokens);
        context.SaveChanges();
    }


    // Call this at startup after EnsureDemoUsers(context, 60):
    public static void SeedShowcaseOffsetExamples(AppDbContext context)
    {
        if (context.Debts.Any(d => d.Remarks == "SHOWCASE-A")) return; // idempotent

        // Build 2 big cycles of 10 users each; one edge is larger so netting yields ONE final payment.
        // Group A: users 11..20
        var A = context.Users.OrderBy(u => u.Id).Skip(10).Take(10).ToList(); // 11..20
        // Group B: users 21..30
        var B = context.Users.OrderBy(u => u.Id).Skip(20).Take(10).ToList(); // 21..30

        var now = DateTime.UtcNow;
        var debts = new List<Debt>();

        // CASE A: ring where every edge is 100, except last edge is 250
        // Result after netting: a single payment of 150 from predecessor of the big edge.
        for (int i = 0; i < A.Count; i++)
        {
            var from = A[i].Id;
            var to = A[(i + 1) % A.Count].Id;
            var amt = (i == A.Count - 1) ? 250 : 100; // the “bump”
            debts.Add(new Debt { FromUserId = from, ToUserId = to, Amount = amt, CreatedAt = now, IsSettled = false, Remarks = "SHOWCASE-A" });
        }

        // CASE B: mixed ring: 8 edges of 200, one of 50, last of 350 → nets to a single payment
        var patternB = new int[B.Count];
        for (int i = 0; i < B.Count; i++) patternB[i] = 200;
        patternB[3] = 50;
        patternB[B.Count - 1] = 350;
        for (int i = 0; i < B.Count; i++)
        {
            var from = B[i].Id;
            var to = B[(i + 1) % B.Count].Id;
            debts.Add(new Debt { FromUserId = from, ToUserId = to, Amount = patternB[i], CreatedAt = now, IsSettled = false, Remarks = "SHOWCASE-B" });
        }

        context.Debts.AddRange(debts);
        context.SaveChanges();

        // activity log
        var acts = debts.Select(d => new DebtActivity
        {
            DebtId = d.Id,
            Action = "Issued",
            Timestamp = now,
            PerformedBy = "system-seed"
        });
        context.DebtActivities.AddRange(acts);
        context.SaveChanges();
    }


    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Debt>(eb =>
        {
            eb.Property(d => d.Amount).HasColumnType("decimal(18,2)");
            eb.Property(d => d.PaidAmount).HasColumnType("decimal(18,2)");
            eb.HasIndex(d => new { d.FromUserId, d.ToUserId, d.IsSettled });
            eb.HasOne(d => d.FromUser)
            .WithMany()
            .HasForeignKey(d => d.FromUserId)
            .OnDelete(DeleteBehavior.Restrict);

            eb.HasOne(d => d.ToUser)
            .WithMany()
            .HasForeignKey(d => d.ToUserId)
            .OnDelete(DeleteBehavior.Restrict);
        });
        base.OnModelCreating(modelBuilder);
        Seed(modelBuilder);
    }
}