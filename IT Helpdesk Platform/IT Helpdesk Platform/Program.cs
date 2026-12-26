using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Data;
using IT_Helpdesk_Platform.Hubs;
using IT_Helpdesk_Platform.Repositories;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using IT_Helpdesk_Platform.Services;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

// Register HelpdeskContext with SQLite provider
builder.Services.AddDbContext<HelpdeskContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// --- 1. AUTHENTICATION SYSTEM SETUP ---
// This must be the ONLY Identity registration
builder.Services.AddIdentity<User, IdentityRole<int>>(options => {
    options.Password.RequireDigit = false;
    options.Password.RequiredLength = 6;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;

    // Set to false so users can log in immediately without needing an email confirmation link
    options.SignIn.RequireConfirmedAccount = false;

    // LOCKOUT
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<HelpdeskContext>()
.AddDefaultTokenProviders();

// --- 2. CONFIGURE APPLICATION COOKIE ---
// Defines where users are redirected if they are not logged in or lack permissions
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Home/GuestDashboard";
});

// --- 3. DEPENDENCY INJECTION: REPOSITORIES ---
builder.Services.AddScoped<IRepositoryWrapper, RepositoryWrapper>();
builder.Services.AddScoped<IDepartmentRepository, DepartmentRepository>();
builder.Services.AddScoped<ICategoryRepository, CategoryRepository>();
builder.Services.AddScoped<ITicketRepository, TicketRepository>();
builder.Services.AddScoped<IKnowledgeBaseRepository, KnowledgeBaseRepository>();
builder.Services.AddScoped<ICommentRepository, CommentRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();

// --- 4. DEPENDENCY INJECTION: SERVICES ---
builder.Services.AddScoped<IDepartmentService, DepartmentService>();
builder.Services.AddScoped<ICategoryService, CategoryService>();
builder.Services.AddScoped<ITicketService, TicketService>();
builder.Services.AddScoped<IKnowledgeBaseService, KnowledgeBaseService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IRecommendationService, RecommendationService>();
builder.Services.AddSingleton<ITicketPredictionService, TicketPredictionService>();
builder.Services.AddSingleton<SlaMonitorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SlaMonitorService>());
builder.Services.AddSignalR();

var app = builder.Build();
bool runningInContainer = string.Equals(
    Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
    "true",
    StringComparison.OrdinalIgnoreCase);

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    if (!runningInContainer)
    {
        app.UseHsts();
    }
}

if (!runningInContainer)
{
    app.UseHttpsRedirection();
}
app.UseRouting();

// --- 5. SECURITY PIPELINE ---
// IMPORTANT: UseAuthentication MUST be called before UseAuthorization
app.UseAuthentication();
app.UseAuthorization();

app.UseStaticFiles();

app.MapControllerRoute(
    name: "root",
    pattern: "",
    defaults: new { controller = "Home", action = "GuestDashboard" });

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapHub<TicketHub>("/ticketHub");

// --- 6. DATABASE MIGRATION & SEEDING ---
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var context = services.GetRequiredService<HelpdeskContext>();
        var userManager = services.GetRequiredService<UserManager<User>>();
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole<int>>>();

        // Ensure parent directory exists for file-backed SQLite databases (e.g. /app/data/helpdesk.db in Docker)
        var rawConn = app.Configuration.GetConnectionString("DefaultConnection");
        if (!string.IsNullOrWhiteSpace(rawConn))
        {
            var csb = new SqliteConnectionStringBuilder(rawConn);
            if (!string.IsNullOrWhiteSpace(csb.DataSource) &&
                !string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                var dbDir = Path.GetDirectoryName(csb.DataSource);
                if (!string.IsNullOrWhiteSpace(dbDir) && !Directory.Exists(dbDir))
                {
                    Directory.CreateDirectory(dbDir);
                }
            }
        }

        // Ensure database schema is migrated first
        context.Database.Migrate();

        // Seed roles, departments, categories, users, knowledge articles, tickets, and comments
        await DbSeeder.SeedAsync(services, context, userManager, roleManager);

        // Pre-train ML.NET ticket classification models on startup
        var predictionService = services.GetRequiredService<ITicketPredictionService>();
        await predictionService.TrainModelFromDatabaseAsync();
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred while migrating and seeding the database.");
    }
}
// -----------------------------

app.Run();

public partial class Program { }
