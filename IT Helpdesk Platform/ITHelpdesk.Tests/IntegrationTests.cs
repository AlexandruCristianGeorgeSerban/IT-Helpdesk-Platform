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

            // Closing an unresolved ticket directly must NOT stamp ResolvedAt and must show Closed SLA badge instead of Resolved
            var unresolved = new Ticket
            {
                Status = "Open",
                Priority = "Medium",
                CreatedAt = DateTime.UtcNow.AddHours(-2),
                DueDate = DateTime.UtcNow.AddDays(3)
            };
            ticketService.ApplyStatusTransition(unresolved, "Closed", "Open", null, null);
            Assert.Null(unresolved.ResolvedAt);
            Assert.NotNull(unresolved.ClosedAt);
            var closedBadge = SlaStatusHelper.GetBadgeInfo(unresolved);
            Assert.NotNull(closedBadge);
            Assert.Equal("Closed (Within SLA)", closedBadge!.Text);
            Assert.DoesNotContain("Resolved", closedBadge.Tooltip, StringComparison.OrdinalIgnoreCase);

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

        [Fact]
        public async Task Refinements_DepartmentsLiveStateCsatAndScopedAgentAlerts_ShouldWorkEndToEnd()
        {
            var tempDbPath = Path.Combine(Path.GetTempPath(), $"helpdesk_refinements_{Guid.NewGuid():N}.db");
            try
            {
                await using var factory = new TestHelpdeskWebAppFactory(tempDbPath);

                // 1. AgentDashboard must filter tickets strictly to the logged-in Agent and hide "Live SignalR" label
                var vladClient = await CreateAuthenticatedClientAsync(factory, "vlad.agent@helpdesk.com", "Agent123!");
                var vladDashResp = await vladClient.GetAsync("/Home/AgentDashboard");
                vladDashResp.EnsureSuccessStatusCode();
                var vladDashHtml = await vladDashResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Live SignalR", vladDashHtml);
                Assert.DoesNotContain("#1 - Laptop screen flickering", vladDashHtml);

                // 2. Scoped SignalR notifications: submitting a System Administration ticket alerts Vlad & Admin, NOT Elena (Hardware)
                var vladCookie = await GetAuthCookieAsync(factory, "vlad.agent@helpdesk.com", "Agent123!");
                var elenaCookie = await GetAuthCookieAsync(factory, "elena.agent@helpdesk.com", "Agent123!");

                var vladToastTcs = new TaskCompletionSource<string>();
                var elenaToastTcs = new TaskCompletionSource<string>();

                await using var vladHub = new HubConnectionBuilder()
                    .WithUrl("http://localhost/ticketHub", opts =>
                    {
                        opts.Transports = HttpTransportType.LongPolling;
                        opts.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                        opts.Headers["Cookie"] = vladCookie;
                    })
                    .Build();
                vladHub.On<System.Text.Json.JsonElement>("ReceiveToastNotification", p =>
                {
                    vladToastTcs.TrySetResult(p.GetProperty("title").GetString() ?? "");
                });
                await vladHub.StartAsync();

                await using var elenaHub = new HubConnectionBuilder()
                    .WithUrl("http://localhost/ticketHub", opts =>
                    {
                        opts.Transports = HttpTransportType.LongPolling;
                        opts.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                        opts.Headers["Cookie"] = elenaCookie;
                    })
                    .Build();
                elenaHub.On<System.Text.Json.JsonElement>("ReceiveToastNotification", p =>
                {
                    elenaToastTcs.TrySetResult(p.GetProperty("title").GetString() ?? "");
                });
                await elenaHub.StartAsync();

                // 3. SubmitTicket as Employee with explicit DepartmentId -> redirects directly to ViewTicket/{id}
                int secCategoryId;
                int sysAdminDeptId;
                using (var scope = factory.Services.CreateScope())
                {
                    var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                    secCategoryId = await ctx.Categories.Where(c => c.Name == "Access & Security").Select(c => c.Id).FirstAsync();
                    sysAdminDeptId = await ctx.Departments.Where(d => d.Name == "System Administration").Select(d => d.Id).FirstAsync();
                }

                var userNoRedirect = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
                var userCookie = await GetAuthCookieAsync(factory, "user@helpdesk.com", "User123!");
                var submitGetReq = new HttpRequestMessage(HttpMethod.Get, "/Tickets/SubmitTicket");
                submitGetReq.Headers.Add("Cookie", userCookie);
                var submitGetResp = await userNoRedirect.SendAsync(submitGetReq);
                submitGetResp.EnsureSuccessStatusCode();
                var submitHtml = await submitGetResp.Content.ReadAsStringAsync();
                Assert.Contains("name=\"DepartmentId\"", submitHtml);
                var submitToken = ExtractAntiForgeryToken(submitHtml);
                var submitCookies = submitGetResp.Headers.TryGetValues("Set-Cookie", out var sc)
                    ? string.Join("; ", new[] { userCookie }.Concat(sc.Select(c => c.Split(';')[0])))
                    : userCookie;

                using var submitPost = new HttpRequestMessage(HttpMethod.Post, "/Tickets/SubmitTicket")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["Title"] = "MFA Token Blocked",
                        ["CategoryId"] = secCategoryId.ToString(),
                        ["DepartmentId"] = sysAdminDeptId.ToString(),
                        ["Priority"] = "High",
                        ["Description"] = "Authenticator app shows invalid security token error.",
                        ["__RequestVerificationToken"] = submitToken
                    })
                };
                submitPost.Headers.Add("Cookie", submitCookies);

                var submitResp = await userNoRedirect.SendAsync(submitPost);
                Assert.Equal(HttpStatusCode.Redirect, submitResp.StatusCode);
                var redirectLocation = submitResp.Headers.Location?.ToString() ?? "";
                Assert.Contains("/Tickets/ViewTicket/", redirectLocation);

                var newTicketIdMatch = Regex.Match(redirectLocation, @"/Tickets/ViewTicket/(\d+)");
                Assert.True(newTicketIdMatch.Success);
                int createdTicketId = int.Parse(newTicketIdMatch.Groups[1].Value);

                // Vlad (assigned System Administration agent) receives toast; Elena (Hardware) does NOT
                var vladAlert = await vladToastTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains($"#{createdTicketId}", vladAlert);
                await Task.Delay(350);
                Assert.False(elenaToastTcs.Task.IsCompleted, "Unrelated Hardware agent must not receive System Administration ticket alert.");

                // 4. ViewTicket displays hierarchical Role (green Support Agents) -> Department -> Agent/Admin dropdown + Agent Actions Category/Department
                var agentTicketHtml = await (await vladClient.GetAsync($"/Tickets/ViewTicket/{createdTicketId}")).Content.ReadAsStringAsync();
                var decodedAgentHtml = System.Net.WebUtility.HtmlDecode(agentTicketHtml);
                Assert.Contains("assign-role-agent", agentTicketHtml);
                Assert.Contains("Support Agents", decodedAgentHtml);
                Assert.Contains("System Administrators", decodedAgentHtml);
                Assert.Contains("Vlad Marinescu — System Administration", decodedAgentHtml);
                Assert.Contains("System Administrator — System Administration", decodedAgentHtml);
                Assert.Contains("id=\"assignedAgentDropdown\"", agentTicketHtml);
                Assert.Contains("id=\"agentActionsCategorySelect\"", agentTicketHtml);
                Assert.Contains("id=\"agentActionsDepartmentSelect\"", agentTicketHtml);

                // Admin viewing someone else's ticket must NOT see CSAT rating card and cannot call CloseWithFeedback
                var adminClient = await CreateAuthenticatedClientAsync(factory, "admin@helpdesk.com", "Admin123!");
                var adminTicketHtml = await (await adminClient.GetAsync($"/Tickets/ViewTicket/{createdTicketId}")).Content.ReadAsStringAsync();
                Assert.DoesNotContain("id=\"csatActionCard\"", adminTicketHtml);
                var adminToken = ExtractAntiForgeryToken(adminTicketHtml);
                using var adminCsatReq = new HttpRequestMessage(HttpMethod.Post, "/Tickets/CloseWithFeedback")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["ticketId"] = createdTicketId.ToString(),
                        ["satisfactionRating"] = "5",
                        ["__RequestVerificationToken"] = adminToken
                    })
                };
                var adminCsatResp = await adminClient.SendAsync(adminCsatReq);
                Assert.Contains("AdministratorDashboard", adminCsatResp.RequestMessage?.RequestUri?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
                var stillOpenLiveJson = await (await adminClient.GetAsync($"/Tickets/GetTicketLiveState/{createdTicketId}")).Content.ReadAsStringAsync();
                Assert.Contains("\"status\":\"Open\"", stillOpenLiveJson);
                Assert.Contains("\"satisfactionRating\":null", stillOpenLiveJson);

                // 5. User can close an Open ticket directly using Skip rating + optional comment (no redundant second Close button),
                // and can also explicitly mark the issue as Resolved when closing
                var userClient = await CreateAuthenticatedClientAsync(factory, "user@helpdesk.com", "User123!");
                var ticketAsUserResp = await userClient.GetAsync($"/Tickets/ViewTicket/{createdTicketId}");
                var ticketAsUserHtml = await ticketAsUserResp.Content.ReadAsStringAsync();
                Assert.Contains("-- Optional: Skip rating --", ticketAsUserHtml);
                Assert.Contains("id=\"markAsResolvedCheck\"", ticketAsUserHtml);
                Assert.DoesNotContain("btnCloseWithoutFeedback", ticketAsUserHtml);

                var closeToken = ExtractAntiForgeryToken(ticketAsUserHtml);
                using var closeReq = new HttpRequestMessage(HttpMethod.Post, "/Tickets/CloseWithFeedback")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["ticketId"] = createdTicketId.ToString(),
                        ["satisfactionRating"] = "",
                        ["feedbackComment"] = "",
                        ["__RequestVerificationToken"] = closeToken
                    })
                };
                closeReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
                var closeResp = await userClient.SendAsync(closeReq);
                closeResp.EnsureSuccessStatusCode();
                var closeJson = await closeResp.Content.ReadAsStringAsync();
                Assert.Contains("\"success\":true", closeJson);
                Assert.Contains("\"status\":\"Closed\"", closeJson);

                var closedLiveResp = await userClient.GetAsync($"/Tickets/GetTicketLiveState/{createdTicketId}");
                closedLiveResp.EnsureSuccessStatusCode();
                var closedLiveJson = await closedLiveResp.Content.ReadAsStringAsync();
                Assert.Contains("\"status\":\"Closed\"", closedLiveJson);
                Assert.Contains("\"resolvedAtText\":null", closedLiveJson);
                Assert.Contains("Closed (Within SLA)", closedLiveJson);
                Assert.DoesNotContain("SLA Met", closedLiveJson);

                // 6. Verify AJAX ReopenTicket + UpdateTicketStatus (changing Category & Support Department) + GetTicketLiveState without page reload
                using var reopenReq = new HttpRequestMessage(HttpMethod.Post, "/Tickets/ReopenTicket")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["ticketId"] = createdTicketId.ToString(),
                        ["__RequestVerificationToken"] = closeToken
                    })
                };
                reopenReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
                var reopenResp = await userClient.SendAsync(reopenReq);
                reopenResp.EnsureSuccessStatusCode();
                var reopenJson = await reopenResp.Content.ReadAsStringAsync();
                Assert.Contains("\"success\":true", reopenJson);
                Assert.Contains("\"status\":\"In Progress\"", reopenJson);

                int netCategoryId;
                int netDeptId;
                using (var scope = factory.Services.CreateScope())
                {
                    var ctx = scope.ServiceProvider.GetRequiredService<HelpdeskContext>();
                    netCategoryId = await ctx.Categories.Where(c => c.Name == "Network").Select(c => c.Id).FirstAsync();
                    netDeptId = await ctx.Departments.Where(d => d.Name == "Network Support").Select(d => d.Id).FirstAsync();
                }

                var agentUpdateToken = ExtractAntiForgeryToken(agentTicketHtml);
                using var updateReq = new HttpRequestMessage(HttpMethod.Post, "/Tickets/UpdateTicketStatus")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["TicketId"] = createdTicketId.ToString(),
                        ["CategoryId"] = netCategoryId.ToString(),
                        ["DepartmentId"] = netDeptId.ToString(),
                        ["Status"] = "In Progress",
                        ["Priority"] = "Critical",
                        ["AssignedAgentId"] = "",
                        ["__RequestVerificationToken"] = agentUpdateToken
                    })
                };
                updateReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
                var updateResp = await vladClient.SendAsync(updateReq);
                updateResp.EnsureSuccessStatusCode();
                var updateJson = await updateResp.Content.ReadAsStringAsync();
                Assert.Contains("\"success\":true", updateJson);

                // Verify live state endpoint reflects updated Category, Support Department (Network Support agent), & filters internal notes from regular user (#1)
                var liveNewResp = await userClient.GetAsync($"/Tickets/GetTicketLiveState/{createdTicketId}");
                liveNewResp.EnsureSuccessStatusCode();
                var liveNewJson = await liveNewResp.Content.ReadAsStringAsync();
                Assert.Contains("\"status\":\"In Progress\"", liveNewJson);
                Assert.Contains("\"priority\":\"Critical\"", liveNewJson);
                Assert.Contains("Network", liveNewJson);
                Assert.Contains("Network Support", liveNewJson);

                var liveTicket1User = await (await userClient.GetAsync("/Tickets/GetTicketLiveState/1")).Content.ReadAsStringAsync();
                Assert.DoesNotContain("Internal diagnostics: Checked warranty batch", liveTicket1User);

                // 7. User closes the In Progress ticket with markAsResolved=true + 5-star CSAT -> sets both ResolvedAt & ClosedAt and shows SLA Met
                using var closeResolvedReq = new HttpRequestMessage(HttpMethod.Post, "/Tickets/CloseWithFeedback")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["ticketId"] = createdTicketId.ToString(),
                        ["satisfactionRating"] = "5",
                        ["feedbackComment"] = "Fixed quickly!",
                        ["markAsResolved"] = "true",
                        ["__RequestVerificationToken"] = closeToken
                    })
                };
                closeResolvedReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
                var closeResolvedResp = await userClient.SendAsync(closeResolvedReq);
                closeResolvedResp.EnsureSuccessStatusCode();
                var resolvedClosedLiveJson = await (await userClient.GetAsync($"/Tickets/GetTicketLiveState/{createdTicketId}")).Content.ReadAsStringAsync();
                Assert.Contains("\"status\":\"Closed\"", resolvedClosedLiveJson);
                Assert.Contains("\"satisfactionRating\":5", resolvedClosedLiveJson);
                Assert.DoesNotContain("\"resolvedAtText\":null", resolvedClosedLiveJson);
                Assert.Contains("SLA Met", resolvedClosedLiveJson);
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
