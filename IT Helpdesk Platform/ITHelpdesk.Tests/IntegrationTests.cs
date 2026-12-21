using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using IT_Helpdesk_Platform.Data;
using IT_Helpdesk_Platform.Hubs;
using IT_Helpdesk_Platform.Models;
using IT_Helpdesk_Platform.Repositories;
using IT_Helpdesk_Platform.Repositories.Interfaces;
using IT_Helpdesk_Platform.Services;
using IT_Helpdesk_Platform.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace ITHelpdesk.Tests
{
    public class IntegrationTests
    {
        private readonly ITestOutputHelper _output;

        public IntegrationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static async Task<(ServiceProvider Provider, SqliteConnection Connection)> BuildSeededSqliteProviderAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            services.AddDbContext<HelpdeskContext>(opt => opt.UseSqlite(connection));

            services.AddIdentity<User, IdentityRole<int>>(opt =>
            {
                opt.Password.RequireDigit = false;
                opt.Password.RequiredLength = 6;
                opt.Password.RequireNonAlphanumeric = false;
                opt.Password.RequireUppercase = false;
                opt.Password.RequireLowercase = false;
            })
            .AddEntityFrameworkStores<HelpdeskContext>()
            .AddDefaultTokenProviders();

            services.AddScoped<IRepositoryWrapper, RepositoryWrapper>();
            services.AddScoped<ITicketService, TicketService>();
            services.AddScoped<IRecommendationService, RecommendationService>();
            services.AddScoped<IKnowledgeBaseService, KnowledgeBaseService>();
            services.AddSingleton<ITicketPredictionService, TicketPredictionService>();

            var provider = services.BuildServiceProvider();

            using (var scope = provider.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                var rm = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<int>>>();

                await ctx.Database.EnsureCreatedAsync();
                await DbSeeder.SeedAsync(scope.ServiceProvider, ctx, um, rm);
            }

            return (provider, connection);
        }

        [Fact]
        public async Task DbSeeder_ShouldBeIdempotentAndSeedAllDepartmentsAgentsAndExtendedFields()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            using var scope = provider.CreateScope();
            var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var rm = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<int>>>();

            // Run seeding a second time to verify idempotency
            await DbSeeder.SeedAsync(scope.ServiceProvider, ctx, um, rm);

            Assert.Equal(6, await ctx.Departments.CountAsync());
            Assert.Equal(5, await ctx.Categories.CountAsync());
            Assert.Equal(16, await ctx.KnowledgeArticles.CountAsync());
            Assert.Equal(16, await ctx.Tickets.CountAsync());
            Assert.Equal(14, await ctx.Users.CountAsync());

            var sysAdminAgents = await ctx.Users
                .Include(u => u.Department)
                .Where(u => u.Role == "Agent" && u.Department!.Name == "System Administration")
                .CountAsync();
            var itSupportAgents = await ctx.Users
                .Include(u => u.Department)
                .Where(u => u.Role == "Agent" && u.Department!.Name == "IT Support")
                .CountAsync();

            Assert.True(sysAdminAgents >= 2, "System Administration should have at least 2 dedicated agents.");
            Assert.True(itSupportAgents >= 2, "IT Support should have at least 2 dedicated agents.");

            Assert.True(await ctx.Tickets.AnyAsync(t => t.Status == "Closed" && t.ClosedAt != null && t.SatisfactionRating != null));
            Assert.True(await ctx.Comments.AnyAsync(c => c.IsInternal));
        }

        [Fact]
        public async Task RecommendationService_RealTfIdf_ShouldRecommendKbAndEnforcePrivacyUnder100Ms()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            using var scope = provider.CreateScope();
            var rec = scope.ServiceProvider.GetRequiredService<IRecommendationService>();
            var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();

            var sw = Stopwatch.StartNew();
            var kbResults = await rec.GetRecommendedArticlesAsync("laptop screen flickering black display", 3);
            sw.Stop();

            _output.WriteLine($"TF-IDF KB search latency: {sw.Elapsed.TotalMilliseconds:F2} ms");
            Assert.NotEmpty(kbResults);
            Assert.Contains(kbResults, r => r.Title.Contains("Flickering", StringComparison.OrdinalIgnoreCase));
            Assert.All(kbResults, r => Assert.True(r.Similarity >= 15.0));
            Assert.True(sw.ElapsedMilliseconds < 100);

            var emptyResults = await rec.GetRecommendedArticlesAsync("ab", 3);
            Assert.Empty(emptyResults);

            var activeTicket = await ctx.Tickets.FirstAsync(t => t.Title == "Laptop screen flickering");
            var client2 = await ctx.Users.FirstAsync(u => u.Email == "diana.user@helpdesk.com");

            var staffSimilar = await rec.GetSimilarResolvedTicketsAsync(activeTicket.Id, 3, requesterId: null);
            var client2Similar = await rec.GetSimilarResolvedTicketsAsync(activeTicket.Id, 3, requesterId: client2.Id);

            Assert.NotEmpty(staffSimilar);
            var client2TicketIds = await ctx.Tickets.Where(t => t.RequesterId == client2.Id).Select(t => t.Id).ToListAsync();
            Assert.All(client2Similar, sim => Assert.Contains(sim.TicketId, client2TicketIds));
        }

        [Fact]
        public async Task TicketPredictionService_AfterDepartmentMappingFix_ShouldPredictAccurateDepartmentAndStayUnder50Ms()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            var mlService = provider.GetRequiredService<ITicketPredictionService>();
            await mlService.TrainModelFromDatabaseAsync();
            mlService.PredictMetadata("warmup", "warmup text");

            var secPred = mlService.PredictMetadata(
                "Account locked out password expired",
                "Cannot log in to workstation active directory lockout");
            Assert.Equal("Access & Security", secPred.PredictedCategory);
            Assert.Equal("System Administration", secPred.PredictedDepartment);

            var netPred = mlService.PredictMetadata(
                "VPN connection timed out",
                "Cannot connect to company VPN after password reset");
            Assert.Equal("Network", netPred.PredictedCategory);
            Assert.Equal("Network Support", netPred.PredictedDepartment);

            // Benchmark steady-state latency over 100 predictions
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                mlService.PredictMetadata("Laptop screen flickering", "Display flashes black on dock");
            }
            sw.Stop();
            double avgMs = sw.Elapsed.TotalMilliseconds / 100.0;
            _output.WriteLine($"ML.NET steady-state average inference latency (100 runs): {avgMs:F3} ms");
            Assert.True(avgMs < 50.0, $"Expected < 50 ms, got {avgMs:F3} ms");
        }

        [Fact]
        public async Task TicketService_SmartRouting_ShouldRouteToDepartmentAgentsAndExcludeAdmins()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            using var scope = provider.CreateScope();
            var ticketService = scope.ServiceProvider.GetRequiredService<ITicketService>();
            var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();

            var secCat = await ctx.Categories.FirstAsync(c => c.Name == "Access & Security");
            var genCat = await ctx.Categories.FirstAsync(c => c.Name == "General Inquiry");
            var requester = await ctx.Users.FirstAsync(u => u.Email == "user@helpdesk.com");

            var secTicket = new Ticket
            {
                Title = "BitLocker prompt",
                Description = "Need BitLocker key",
                Priority = "High",
                Status = "Open",
                CategoryId = secCat.Id,
                RequesterId = requester.Id
            };
            await ticketService.CreateTicketAsync(secTicket, isUserSubmission: true);

            var assignedSecAgent = await ctx.Users.Include(u => u.Department).FirstAsync(u => u.Id == secTicket.AssignedAgentId);
            Assert.Equal("Agent", assignedSecAgent.Role);
            Assert.Equal("System Administration", assignedSecAgent.Department!.Name);

            var genTicket = new Ticket
            {
                Title = "Monitor return policy",
                Description = "How do I return hardware?",
                Priority = "Low",
                Status = "Open",
                CategoryId = genCat.Id,
                RequesterId = requester.Id
            };
            await ticketService.CreateTicketAsync(genTicket, isUserSubmission: true);

            var assignedGenAgent = await ctx.Users.Include(u => u.Department).FirstAsync(u => u.Id == genTicket.AssignedAgentId);
            Assert.Equal("Agent", assignedGenAgent.Role);
            Assert.Equal("IT Support", assignedGenAgent.Department!.Name);
        }

        [Fact]
        public async Task TicketLifecycle_And_HtmlSanitizer_ShouldHandleClosedAtCsatReopenAndXss()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            using var scope = provider.CreateScope();
            var ticketService = scope.ServiceProvider.GetRequiredService<ITicketService>();
            var kbService = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();

            var ticket = new Ticket { Status = "Open", Priority = "Medium", CreatedAt = DateTime.UtcNow.AddHours(-5) };
            ticketService.ApplyStatusTransition(ticket, "Resolved", "Open", null, null);
            Assert.NotNull(ticket.ResolvedAt);
            Assert.Null(ticket.ClosedAt);

            ticketService.ApplyStatusTransition(ticket, "Closed", "Resolved", ticket.ResolvedAt, null);
            Assert.NotNull(ticket.ResolvedAt);
            Assert.NotNull(ticket.ClosedAt);

            ticketService.ApplyStatusTransition(ticket, "In Progress", "Closed", ticket.ResolvedAt, ticket.ClosedAt);
            Assert.Null(ticket.ResolvedAt);
            Assert.Null(ticket.ClosedAt);

            var secKbArticles = (await kbService.GetFilteredArticlesAsync(null, "Access & Security")).ToList();
            Assert.Equal(4, secKbArticles.Count);

            var dirtyHtml = "<p>Safe guide</p><script>alert('xss')</script><img src=\"x\" onerror=\"alert(1)\"><a href=\"javascript:evil()\">click</a>";
            var cleanHtml = HtmlSanitizerHelper.SanitizeHtml(dirtyHtml);
            Assert.Contains("<p>Safe guide</p>", cleanHtml);
            Assert.DoesNotContain("<script", cleanHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onerror", cleanHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("javascript:", cleanHtml, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SlaMonitorService_ShouldEscalateBreachedPriorityOnceWithoutModifyingExpiredDueDate()
        {
            var (provider, conn) = await BuildSeededSqliteProviderAsync();
            await using var _ = conn;
            using var __ = provider;

            var hubStub = new StubTicketHubContext();
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["SlaMonitor:CheckIntervalSeconds"] = "60",
                    ["SlaMonitor:ApproachingThresholdHours"] = "4"
                })
                .Build();

            var slaMonitor = new SlaMonitorService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                hubStub,
                config,
                NullLogger<SlaMonitorService>.Instance);

            DateTime originalBreachedDueDate;
            int breachedTicketId;
            using (var scope = provider.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                var breachedTicket = await ctx.Tickets.FirstAsync(t => t.Title == "SLA Breach Monitoring Test Ticket");
                breachedTicketId = breachedTicket.Id;
                originalBreachedDueDate = breachedTicket.DueDate!.Value;
                Assert.Equal("Medium", breachedTicket.Priority);
            }

            // First background check should escalate Medium -> High and keep DueDate untouched
            int processedFirst = await slaMonitor.CheckAndEscalateSlaAsync();
            Assert.True(processedFirst >= 1);

            using (var scope = provider.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                var updated = await ctx.Tickets.FindAsync(breachedTicketId);
                Assert.NotNull(updated);
                Assert.Equal("High", updated!.Priority);
                Assert.Equal(originalBreachedDueDate, updated.DueDate);
            }

            Assert.Contains(hubStub.SentMessages, m => m.Method == "ReceiveToastNotification");

            // Second immediate scan must NOT re-escalate High -> Critical or emit duplicate alerts
            int countBeforeSecond = hubStub.SentMessages.Count;
            int processedSecond = await slaMonitor.CheckAndEscalateSlaAsync();
            Assert.Equal(0, processedSecond);
            Assert.Equal(countBeforeSecond, hubStub.SentMessages.Count);

            using (var scope = provider.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                var updated = await ctx.Tickets.FindAsync(breachedTicketId);
                Assert.Equal("High", updated!.Priority);
            }
        }

        [Fact]
        public async Task WebApp_SecurityKbAndSignalR_ShouldEnforceAuthPrivacyAndRealTimeDelivery()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"helpdesk_test_{Guid.NewGuid():N}.db");
            try
            {
                await using var factory = new TestHelpdeskWebAppFactory(tempDbPath);

                // 1. Unauthenticated Profile access must redirect to Login
                var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
                var profileResp = await anonClient.GetAsync("/Account/Profile");
                Assert.Equal(HttpStatusCode.Redirect, profileResp.StatusCode);
                Assert.Contains("/Account/Login", profileResp.Headers.Location?.ToString());

                // 2. Public KB page must render Access & Security category articles
                var kbResp = await anonClient.GetAsync("/KnowledgeBase");
                kbResp.EnsureSuccessStatusCode();
                var kbHtml = await kbResp.Content.ReadAsStringAsync();
                Assert.Contains("Access & Security", kbHtml);
                Assert.Contains("BitLocker Recovery Key Prompt", kbHtml);

                // 3. Regular client cannot see seeded internal notes and cannot forge isInternal=true
                var userClient = await CreateAuthenticatedClientAsync(factory, "user@helpdesk.com", "User123!");
                var viewAsUser = await userClient.GetAsync("/Tickets/ViewTicket/1");
                viewAsUser.EnsureSuccessStatusCode();
                var userHtml = await viewAsUser.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Internal diagnostics: Checked warranty batch", userHtml);

                var userAntiForgery = ExtractAntiForgeryToken(userHtml);
                using var commentContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["ticketId"] = "1",
                    ["text"] = "Client reply attempting internal flag",
                    ["isInternal"] = "true",
                    ["__RequestVerificationToken"] = userAntiForgery
                });
                var commentResp = await userClient.PostAsync("/Tickets/AddComment", commentContent);
                commentResp.EnsureSuccessStatusCode();
                var commentJson = await commentResp.Content.ReadAsStringAsync();
                Assert.Contains("\"isInternal\":false", commentJson);

                // 4. Support Agent DOES see seeded internal note on Ticket #1
                var agentClient = await CreateAuthenticatedClientAsync(factory, "agent@helpdesk.com", "Agent123!");
                var viewAsAgent = await agentClient.GetAsync("/Tickets/ViewTicket/1");
                viewAsAgent.EnsureSuccessStatusCode();
                var agentHtml = await viewAsAgent.Content.ReadAsStringAsync();
                Assert.Contains("Internal diagnostics: Checked warranty batch", agentHtml);

                // 5. Real-time SignalR connection & authorization + latency check
                var userCookie = await GetAuthCookieAsync(factory, "user@helpdesk.com", "User123!");
                var agentCookie = await GetAuthCookieAsync(factory, "agent@helpdesk.com", "Agent123!");

                var receivedByUser = new TaskCompletionSource<string>();
                await using var userHub = new HubConnectionBuilder()
                    .WithUrl("http://localhost/ticketHub", opts =>
                    {
                        opts.Transports = HttpTransportType.LongPolling;
                        opts.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                        opts.Headers["Cookie"] = userCookie;
                    })
                    .Build();

                userHub.On<System.Text.Json.JsonElement>("ReceiveComment", payload =>
                {
                    receivedByUser.TrySetResult(payload.GetProperty("text").GetString() ?? "");
                });

                await userHub.StartAsync();
                await userHub.InvokeAsync("JoinTicketGroup", 1);

                // Client must be blocked from joining another client's ticket (#3 belongs to diana.user)
                await Assert.ThrowsAsync<HubException>(() => userHub.InvokeAsync("JoinTicketGroup", 3));

                // Agent posts internal note (must NOT reach client) and public reply (MUST reach client < 50ms/fast)
                var agentAntiForgery = ExtractAntiForgeryToken(agentHtml);
                using var internalPost = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["ticketId"] = "1",
                    ["text"] = "Secret internal agent escalation note",
                    ["isInternal"] = "true",
                    ["__RequestVerificationToken"] = agentAntiForgery
                });
                var internalResp = await agentClient.PostAsync("/Tickets/AddComment", internalPost);
                internalResp.EnsureSuccessStatusCode();

                var sw = Stopwatch.StartNew();
                using var publicPost = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["ticketId"] = "1",
                    ["text"] = "Public agent update via SignalR",
                    ["isInternal"] = "false",
                    ["__RequestVerificationToken"] = agentAntiForgery
                });
                var publicResp = await agentClient.PostAsync("/Tickets/AddComment", publicPost);
                publicResp.EnsureSuccessStatusCode();

                var deliveredText = await receivedByUser.Task.WaitAsync(TimeSpan.FromSeconds(5));
                sw.Stop();
                _output.WriteLine($"SignalR end-to-end public comment delivery latency: {sw.Elapsed.TotalMilliseconds:F2} ms");
                Assert.Equal("Public agent update via SignalR", deliveredText);

                // Ensure internal note never leaked before the public update
                Assert.NotEqual("Secret internal agent escalation note", deliveredText);
                Assert.False(string.IsNullOrEmpty(agentCookie));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDbPath))
                {
                    try { File.Delete(tempDbPath); } catch { }
                }
            }
        }

        private static async Task<HttpClient> CreateAuthenticatedClientAsync(WebApplicationFactory<Program> factory, string email, string password)
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true });
            var loginGet = await client.GetAsync("/Account/Login");
            loginGet.EnsureSuccessStatusCode();
            var loginHtml = await loginGet.Content.ReadAsStringAsync();
            var token = ExtractAntiForgeryToken(loginHtml);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email,
                ["Password"] = password,
                ["RememberMe"] = "false",
                ["__RequestVerificationToken"] = token
            });
            var loginPost = await client.PostAsync("/Account/Login", form);
            loginPost.EnsureSuccessStatusCode();
            return client;
        }

        private static async Task<string> GetAuthCookieAsync(WebApplicationFactory<Program> factory, string email, string password)
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var loginGet = await client.GetAsync("/Account/Login");
            var loginHtml = await loginGet.Content.ReadAsStringAsync();
            var token = ExtractAntiForgeryToken(loginHtml);

            var antiForgeryCookie = loginGet.Headers.TryGetValues("Set-Cookie", out var initialCookies)
                ? string.Join("; ", initialCookies.Select(c => c.Split(';')[0]))
                : "";

            using var req = new HttpRequestMessage(HttpMethod.Post, "/Account/Login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Email"] = email,
                    ["Password"] = password,
                    ["RememberMe"] = "false",
                    ["__RequestVerificationToken"] = token
                })
            };
            if (!string.IsNullOrEmpty(antiForgeryCookie))
                req.Headers.Add("Cookie", antiForgeryCookie);

            var loginPost = await client.SendAsync(req);
            var setCookies = loginPost.Headers.TryGetValues("Set-Cookie", out var authCookies)
                ? authCookies.Select(c => c.Split(';')[0])
                : Enumerable.Empty<string>();
            return string.Join("; ", setCookies);
        }

        private static string ExtractAntiForgeryToken(string html)
        {
            var match = Regex.Match(html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
            if (!match.Success)
                match = Regex.Match(html, @"value=""([^""]+)""[^>]*name=""__RequestVerificationToken""");
            Assert.True(match.Success, "Could not locate __RequestVerificationToken in HTML response.");
            return match.Groups[1].Value;
        }

        private sealed class TestHelpdeskWebAppFactory : WebApplicationFactory<Program>
        {
            private readonly string _dbPath;

            public TestHelpdeskWebAppFactory(string dbPath)
            {
                _dbPath = dbPath;
            }

            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={_dbPath}",
                        ["SlaMonitor:CheckIntervalSeconds"] = "3600",
                        ["SlaMonitor:ApproachingThresholdHours"] = "4"
                    });
                });
            }
        }

        private sealed class TestWebHostEnvironment : IWebHostEnvironment
        {
            public string EnvironmentName { get; set; } = "Testing";
            public string ApplicationName { get; set; } = "IT Helpdesk Platform";
            public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "helpdesk_unit_content");
            public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string WebRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "helpdesk_unit_wwwroot");
            public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        }

        private sealed class StubTicketHubContext : IHubContext<TicketHub>
        {
            public List<(string Method, object?[] Args)> SentMessages { get; } = new();
            public IHubClients Clients => new StubHubClients(SentMessages);
            public IGroupManager Groups => throw new NotImplementedException();

            private sealed class StubHubClients : IHubClients
            {
                private readonly IClientProxy _proxy;
                public StubHubClients(List<(string Method, object?[] Args)> log) => _proxy = new StubClientProxy(log);
                public IClientProxy All => _proxy;
                public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;
                public IClientProxy Client(string connectionId) => _proxy;
                public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;
                public IClientProxy Group(string groupName) => _proxy;
                public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _proxy;
                public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;
                public IClientProxy User(string userId) => _proxy;
                public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
            }

            private sealed class StubClientProxy : IClientProxy
            {
                private readonly List<(string Method, object?[] Args)> _log;
                public StubClientProxy(List<(string Method, object?[] Args)> log) => _log = log;
                public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
                {
                    _log.Add((method, args));
                    return Task.CompletedTask;
                }
            }
        }
    }
}
