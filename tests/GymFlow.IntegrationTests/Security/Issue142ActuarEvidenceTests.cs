using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Persistence.Repositories;
using Xunit;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    private sealed class ActuarImportClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public async Task EnrollmentKeysRemainStableAndLinkNativeAndLegacyAliasesWithoutDuplicates()
    {
        const string source = "actuar";
        await using var factory = new TestApi();
        using var client = factory.CreateClient();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var legacy = await CreateReleasedMigratedEnrollment(factory, client, source, "ACTUAR-ASSINATURA-LEGADA");
        DateOnly legacyStart = default, legacyEnd = default;
        Guid legacySessionId = default;
        factory.WithDb(db =>
        {
            (legacyStart, legacyEnd) = db.Enrollments.Where(e => e.Id == legacy.EnrollmentId)
                .Select(e => new ValueTuple<DateOnly, DateOnly>(e.StartDate, e.EndDate)).Single();
            legacySessionId = db.MigrationExternalReferences.Single(r => r.ExternalId == legacy.EnrollmentExternalId)
                .MigrationSessionId;
            var batch = db.MigrationBatches.Single(b => b.MigrationSessionId == legacySessionId &&
                b.EntityType == MigrationEntityType.Enrollments);
            using var stored = JsonDocument.Parse(batch.ResultJson);
            batch.ResultJson = stored.RootElement.GetProperty("rows").GetRawText();
            db.SaveChanges();
        });
        var legacySession = await client.GetFromJsonAsync<JsonElement>($"/api/migrations/{legacySessionId}");
        Assert.Contains(legacySession.GetProperty("results").EnumerateArray(), result =>
            result.GetProperty("externalId").GetString() == legacy.EnrollmentExternalId &&
            result.GetProperty("targetId").GetGuid() == legacy.EnrollmentId);

        object Row(int number, DateOnly? start, DateOnly end, string? id = null) => new
        {
            rowNumber = number, externalId = id, studentExternalId = legacy.StudentExternalId,
            planExternalId = "plan-p0", startDate = start?.ToString("yyyy-MM-dd"),
            endDate = end.ToString("yyyy-MM-dd"), chargeState = "Pending"
        };

        async Task<JsonElement> Preview(Guid session, params object[] rows)
        {
            using var response = await client.PostAsJsonAsync($"/api/migrations/{session}/preview", new { entityType = 3, rows });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<HttpStatusCode> Confirm(Guid session, JsonElement preview, string action, Guid? targetId = null)
        {
            var decisions = preview.GetProperty("rows").EnumerateArray().Select(row => new
                { rowNumber = row.GetProperty("rowNumber").GetInt32(), action, targetId }).ToArray();
            var batch = preview.GetProperty("batchId").GetGuid();
            using var response = await client.PostAsJsonAsync($"/api/migrations/{session}/batches/{batch}/confirm",
                new { fingerprint = preview.GetProperty("fingerprint").GetString(), decisions });
            return response.StatusCode;
        }

        async Task<JsonElement> Release(Guid session)
        {
            using var response = await client.PostAsJsonAsync($"/api/migrations/{session}/release", new { });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("results");
        }

        static string Key(JsonElement row) => row.GetProperty("values").GetProperty("externalId").GetString()!;
        var firstEnd = legacyEnd.AddMonths(12);
        var secondEnd = firstEnd.AddMonths(12);
        var first = await CreateMigrationSession(client, "Insert stable cycles", source);
        var preview = await Preview(first, Row(2, null, firstEnd), Row(3, firstEnd, secondEnd));
        var key = Key(preview.GetProperty("rows")[0]);
        Assert.Equal("newCycle", preview.GetProperty("rows")[0].GetProperty("values").GetProperty("classification").GetString());
        var otherKey = Key(preview.GetProperty("rows")[1]);
        Assert.StartsWith("cycle-v1-", key);
        Assert.NotEqual(key, otherKey);
        Assert.Equal(legacyEnd.ToString("yyyy-MM-dd"), preview.GetProperty("rows")[0]
            .GetProperty("values").GetProperty("startDate").GetString());
        Assert.Equal(HttpStatusCode.NoContent, await Confirm(first, preview, "ImportNew"));

        using var resumed = factory.CreateClient();
        resumed.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var resumedSession = await resumed.GetFromJsonAsync<JsonElement>($"/api/migrations/{first}");
        var savedBatch = Assert.Single(resumedSession.GetProperty("batches").EnumerateArray());
        Assert.Equal("Confirmed", savedBatch.GetProperty("status").GetString());
        var savedBatchId = savedBatch.GetProperty("batchId").GetGuid();
        var savedReview = await resumed.GetFromJsonAsync<JsonElement>($"/api/migrations/{first}/batches/{savedBatchId}/review");
        Assert.Equal(preview.GetProperty("fingerprint").GetString(), savedReview.GetProperty("fingerprint").GetString());
        Assert.Equal(2, savedReview.GetProperty("decisions").GetArrayLength());

        async Task StageHistory(Guid session, bool isReplay)
        {
            var rows = new[] { key, legacy.EnrollmentExternalId }.Select((alias, i) => new
            {
                rowNumber = i + 2, externalId = $"historical-resume-{i}", studentExternalId = legacy.StudentExternalId,
                enrollmentExternalId = alias, chargeState = "Paid", historicalEvidenceSha256 = new string((char)('b' + i), 64)
            });
            using var staged = await resumed.PostAsJsonAsync($"/api/migrations/{session}/preview", new { entityType = 4, rows });
            Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
            var financial = await staged.Content.ReadFromJsonAsync<JsonElement>();
            var decisions = financial.GetProperty("rows").EnumerateArray().Select(row =>
            {
                Assert.Equal(!isReplay, row.GetProperty("requiresFinancialResolution").GetBoolean());
                return new
                {
                    rowNumber = row.GetProperty("rowNumber").GetInt32(), action = "ImportNew",
                    financialStateResolution = isReplay ? null : "UseFinancialFile"
                };
            }).ToArray();
            var batch = financial.GetProperty("batchId").GetGuid();
            using var confirmed = await resumed.PostAsJsonAsync($"/api/migrations/{session}/batches/{batch}/confirm",
                new { fingerprint = financial.GetProperty("fingerprint").GetString(), decisions });
            Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        }

        await StageHistory(first, isReplay: false);
        var inserted = await Release(first);
        var insertedId = inserted.EnumerateArray().Single(row => row.GetProperty("externalId").GetString() == key)
            .GetProperty("targetId").GetGuid();

        var repeat = await CreateMigrationSession(client, "Reordered cycles", source);
        var reordered = await Preview(repeat, Row(9, firstEnd, secondEnd), Row(10, legacyEnd, firstEnd));
        Assert.Equal(otherKey, Key(reordered.GetProperty("rows")[0]));
        Assert.Equal(key, Key(reordered.GetProperty("rows")[1]));
        Assert.Equal("unchanged", reordered.GetProperty("rows")[1].GetProperty("values").GetProperty("classification").GetString());
        Assert.Equal(HttpStatusCode.NoContent, await Confirm(repeat, reordered, "ImportNew"));
        await StageHistory(repeat, isReplay: true);
        Assert.All((await Release(repeat)).EnumerateArray(), row =>
            Assert.Equal("AlreadyLinked", row.GetProperty("status").GetString()));

        foreach (var (row, target) in new[]
        {
            (Row(2, legacyEnd, firstEnd, "NATIVE-LATER"), insertedId),
            (Row(2, legacyStart, legacyEnd), legacy.EnrollmentId)
        })
        {
            var session = await CreateMigrationSession(client, "Link exact cycle", source);
            var candidate = await Preview(session, row);
            var candidateRow = candidate.GetProperty("rows")[0];
            Assert.Equal(target, Assert.Single(candidateRow.GetProperty("candidates").EnumerateArray())
                .GetProperty("targetId").GetGuid());
            Assert.Equal(HttpStatusCode.BadRequest, await Confirm(session, candidate, "ImportNew"));
            Assert.Equal(HttpStatusCode.NoContent, await Confirm(session, candidate, "LinkExisting", target));
            Assert.Equal(target, (await Release(session))[0].GetProperty("targetId").GetGuid());
        }

        var conflicts = await CreateMigrationSession(client, "Invalid stable keys", source);
        var invalid = await Preview(conflicts, Row(2, legacyEnd, secondEnd, key),
            Row(3, secondEnd, secondEnd.AddMonths(12)), Row(4, secondEnd, secondEnd.AddMonths(12)));
        Assert.All(invalid.GetProperty("rows").EnumerateArray(),
            row => Assert.False(row.GetProperty("isValid").GetBoolean()));

        var overlap = await CreateMigrationSession(client, "Overlapping cycle", source);
        var overlapping = await Preview(overlap, Row(2, legacyEnd.AddDays(1), firstEnd));
        Assert.Equal("review", overlapping.GetProperty("rows")[0].GetProperty("values").GetProperty("classification").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, await Confirm(overlap, overlapping, "ImportNew"));

        var otherAdmin = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(otherAdmin));
        var foreign = await CreateMigrationSession(client, "Foreign aliases", source);
        var unresolved = (await Preview(foreign, Row(2, legacyEnd, firstEnd))).GetProperty("rows")[0];
        Assert.False(unresolved.GetProperty("isValid").GetBoolean());
        Assert.Empty(unresolved.GetProperty("candidates").EnumerateArray());
        factory.WithDb(db =>
        {
            Assert.Equal(3, db.Enrollments.Count());
            Assert.Equal(3, db.Charges.Count());
            var historical = db.Charges.Where(charge => charge.Status == ChargeStatus.Paid).ToList();
            Assert.Equal(2, historical.Count);
            Assert.All(historical, charge =>
            {
                Assert.Equal(PaymentOrigin.Migration, charge.PaymentOrigin);
                Assert.Null(charge.PaidAmount);
                Assert.Null(charge.PaidAt);
            });
            Assert.Empty(db.FinancialAuditLogs.Where(log => log.Action == FinancialAuditAction.PaymentConfirmed));
            Assert.Equal(legacy.EnrollmentId, db.MigrationExternalReferences
                .Single(r => r.ExternalId == legacy.EnrollmentExternalId).TargetEntityId);
            var original = db.Enrollments.Single(e => e.Id == legacy.EnrollmentId);
            db.Enrollments.Add(new GymFlow.Domain.Entities.Enrollment
            {
                Id = Guid.NewGuid(), StudentId = original.StudentId, PlanId = original.PlanId,
                StartDate = original.StartDate, EndDate = original.EndDate,
                Status = EnrollmentStatus.Cancelled, PlanName = original.PlanName
            });
            db.SaveChanges();
        });
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var historical = await CreateMigrationSession(client, "Ambiguous historical cycles", source);
        var ambiguous = (await Preview(historical, Row(2, legacyStart, legacyEnd, "NEW-NATIVE")))
            .GetProperty("rows")[0];
        Assert.False(ambiguous.GetProperty("isValid").GetBoolean());
        Assert.Equal("review", ambiguous.GetProperty("values").GetProperty("classification").GetString());
        Assert.Empty(ambiguous.GetProperty("candidates").EnumerateArray());
        var known = (await Preview(historical, Row(2, legacyStart, legacyEnd, legacy.EnrollmentExternalId)))
            .GetProperty("rows")[0];
        Assert.True(known.GetProperty("isValid").GetBoolean());
        Assert.Equal(legacy.EnrollmentId, known.GetProperty("existingTargetId").GetGuid());
        var revised = await CreateMigrationSession(client, "Concurrent contract revision", source);
        var beforeChange = await Preview(revised, Row(2, legacyEnd, firstEnd, "NATIVE-LATER"));
        Assert.Equal(HttpStatusCode.NoContent, await Confirm(revised, beforeChange, "ImportNew"));
        factory.WithDb(db =>
        {
            db.Enrollments.Single(e => e.Id == insertedId).PlanPrice = 130m;
            db.SaveChanges();
        });
        using var stale = await client.PostAsJsonAsync($"/api/migrations/{revised}/release", new { });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var changed = await Preview(await CreateMigrationSession(client, "Review changed contract", source),
            Row(2, legacyEnd, firstEnd, "NATIVE-LATER"));
        Assert.Equal("review", changed.GetProperty("rows")[0].GetProperty("values")
            .GetProperty("classification").GetString());
    }

    [Fact]
    public async Task ReconstructsContractStartWithoutChangingExistingEnrollment()
    {
        await using var factory = new TestApi();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var sessionId = await CreateMigrationSession(client, "Reconstructed contract dates", "actuar");

        async Task<JsonElement> Preview(int entityType, object[] rows)
        {
            using var response = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/preview", new { entityType, rows });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task Confirm(JsonElement preview)
        {
            var decisions = preview.GetProperty("rows").EnumerateArray().Select(row => new
            {
                rowNumber = row.GetProperty("rowNumber").GetInt32(),
                action = row.GetProperty("isValid").GetBoolean() ? "ImportNew" : "Ignore"
            }).ToArray();
            var batchId = preview.GetProperty("batchId").GetGuid();
            using var response = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/batches/{batchId}/confirm",
                new { fingerprint = preview.GetProperty("fingerprint").GetString(), decisions });
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        string[] months = ["1", "3", "6", "12"];
        object Row(int n, string plan, string? duration, string? start, string? end, string? alias = null) => new
        {
            rowNumber = n, externalId = alias ?? $"cycle-{n}", studentExternalId = $"student-{n}",
            planExternalId = plan, durationMonths = duration, startDate = start, endDate = end,
            chargeDueDate = "2024-01-05", chargeState = "Pending"
        };

        await Confirm(await Preview(1, Enumerable.Range(2, 8).Select(n => (object)new
        {
            rowNumber = n, externalId = $"student-{n}", name = $"Synthetic reconstruction {n}"
        }).ToArray()));
        await Confirm(await Preview(2, months.Select((duration, i) => (object)new
        {
            rowNumber = i + 2, externalId = $"plan-{duration}", name = $"Plan {duration}",
            price = "90", durationMonths = duration, billingCycle = duration
        }).ToArray()));

        object[] rows =
        [
            Row(2, "plan-1", null, null, "2024-03-31"),
            Row(3, "plan-3", "3", null, "2025-05-31"),
            Row(4, "plan-6", "6", null, "2024-08-31"),
            Row(5, "plan-12", "12", null, "2024-02-29"),
            Row(6, "plan-1", "1", "2024-01-07", "2024-03-31"),
            Row(7, "plan-1", "3", null, "2024-03-31"),
            Row(8, "plan-1", "1", null, null),
            Row(9, "unknown-plan", null, null, "2024-03-31")
        ];
        var preview = await Preview(3, rows);
        var repeated = await Preview(3, rows);
        Assert.Equal(preview.GetProperty("batchId").GetGuid(), repeated.GetProperty("batchId").GetGuid());
        Assert.Equal(preview.GetProperty("fingerprint").GetString(), repeated.GetProperty("fingerprint").GetString());
        var entries = preview.GetProperty("rows").EnumerateArray().ToArray();
        string[] expected = ["2024-02-29", "2025-02-28", "2024-02-29", "2023-02-28", "2024-01-07"];
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(entries[i].GetProperty("isValid").GetBoolean());
            var values = entries[i].GetProperty("values");
            Assert.Equal(expected[i], values.GetProperty("startDate").GetString());
            Assert.Equal("2024-01-05", values.GetProperty("chargeDueDate").GetString());
            if (i < 4)
                Assert.Equal("endDateMinusDurationMonths", values.GetProperty("startDateSource").GetString());
            else
                Assert.False(values.TryGetProperty("startDateSource", out _));
        }
        Assert.All(entries.Skip(5), row => Assert.False(row.GetProperty("isValid").GetBoolean()));
        await Confirm(preview);
        using var release = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/release", new { });
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        var results = (await release.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(4, results.Count(row => row.TryGetProperty("startDateSource", out _)));

        sessionId = await CreateMigrationSession(client, "Reimport reconstructed contracts", "actuar");
        var conflict = await Preview(3, [Row(2, "plan-1", null, null, "2024-04-30")]);
        Assert.False(conflict.GetProperty("rows")[0].GetProperty("isValid").GetBoolean());
        var same = await Preview(3, [rows[0]]);
        await Confirm(same);
        var conflictingBatch = conflict.GetProperty("batchId").GetGuid();
        using var discard = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/batches/{conflictingBatch}/discard", new { });
        Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);
        using var replay = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/release", new { });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("AlreadyLinked", (await replay.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("results")[0].GetProperty("status").GetString());
        factory.WithDb(db =>
        {
            Assert.Equal(5, db.Enrollments.Count());
            var student = db.Students.Single(s => s.Name == "Synthetic reconstruction 2");
            var enrollment = db.Enrollments.Single(e => e.StudentId == student.Id);
            Assert.Equal(new DateOnly(2024, 2, 29), enrollment.StartDate);
            Assert.Equal(new DateOnly(2024, 3, 31), enrollment.EndDate);
            Assert.Equal(new DateOnly(2024, 1, 5), db.Charges.Single(c => c.EnrollmentId == enrollment.Id).DueDate);
        });
    }

    [Fact]
    public async Task ActuarEvidenceImportKeepsPaidCurrentExpiredAndFuturePeriodsSeparateFromNewRevenue()
    {
        const string tenantTimeZone = "America/Sao_Paulo";
        var utcMidnight = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        await using var factory = new TestApi
        {
            EnabledTimeZone = tenantTimeZone,
            ClockOverride = new ActuarImportClock(utcMidnight)
        };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var sessionResponse = await client.PostAsJsonAsync("/api/migrations", new
        {
            name = "Synthetic Actuar dates", sourceNamespace = "actuar"
        });
        Assert.Equal(HttpStatusCode.Created, sessionResponse.StatusCode);
        var sessionId = (await sessionResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            utcMidnight.UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById(tenantTimeZone)));
        var suffixes = new[] { "current", "expired", "future" };
        var payloads = new List<(int Type, object[] Rows)>();

        async Task Stage(int type, object[] rows)
        {
            var response = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/preview", new { entityType = type, rows });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
            var decisions = preview.GetProperty("rows").EnumerateArray().Select(row => new
            {
                rowNumber = row.GetProperty("rowNumber").GetInt32(), action = "ImportNew",
                financialStateResolution = row.TryGetProperty("requiresFinancialResolution", out var conflict) && conflict.GetBoolean()
                    ? "UseFinancialFile" : null
            }).ToArray();
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(
                $"/api/migrations/{sessionId}/batches/{preview.GetProperty("batchId").GetGuid()}/confirm",
                new { fingerprint = preview.GetProperty("fingerprint").GetString(), decisions })).StatusCode);
        }

        payloads.Add((1, suffixes.Select((s, i) => (object)new
        {
            rowNumber = i + 2, externalId = "student-" + s, name = "Synthetic Actuar " + s
        }).ToArray()));
        payloads.Add((2, [new
        {
            rowNumber = 2, externalId = "plan-dates", name = "Synthetic Plan", price = "100,00",
            durationMonths = "1", billingCycle = "monthly"
        }]));
        var dates = new[]
        {
            (Start: today.AddDays(-29), End: today.AddDays(1)),
            (Start: today.AddDays(-30), End: today),
            (Start: today.AddDays(1), End: today.AddDays(31))
        };
        payloads.Add((3, suffixes.Select((s, i) => (object)new
        {
            rowNumber = i + 2, externalId = "enrollment-" + s, studentExternalId = "student-" + s,
            planExternalId = "plan-dates", name = "Synthetic Plan", price = "100,00",
            durationMonths = "1", billingCycle = "monthly",
            startDate = dates[i].Start.ToString("yyyy-MM-dd"),
            endDate = dates[i].End.ToString("yyyy-MM-dd"), chargeState = "Pending"
        }).ToArray()));
        payloads.Add((4, suffixes.Select((s, i) => (object)new
        {
            rowNumber = i + 2, externalId = "financial-" + s, studentExternalId = "student-" + s,
            enrollmentExternalId = "enrollment-" + s, chargeState = "Paid",
            historicalEvidenceSha256 = new string((char)('a' + i), 64)
        }).ToArray()));
        foreach (var (type, rows) in payloads)
            await Stage(type, rows);
        using var release = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/release", new { });
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);

        using var replaySession = await client.PostAsJsonAsync("/api/migrations", new
        {
            name = "Synthetic Actuar dates replay", sourceNamespace = "actuar"
        });
        Assert.Equal(HttpStatusCode.Created, replaySession.StatusCode);
        sessionId = (await replaySession.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        foreach (var (type, rows) in payloads)
            await Stage(type, rows);
        using var replay = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/release", new { });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var results = (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("results");
        Assert.Equal(10, results.GetArrayLength());
        Assert.All(results.EnumerateArray(), result =>
            Assert.Equal("AlreadyLinked", result.GetProperty("status").GetString()));

        factory.WithDb(db =>
        {
            var imported = db.Enrollments.Where(e => e.Student.Name.StartsWith("Synthetic Actuar "))
                .Select(e => new { e.Student.Name, e.StartDate, e.EndDate, e.Status,
                    ChargeStatus = e.Charge!.Status, e.Charge.Origin, e.Charge.PaymentOrigin,
                    e.Charge.PaidAmount, e.Charge.PaidAt }).ToList();
            Assert.Equal(3, imported.Count);
            Assert.All(imported, e =>
            {
                Assert.Equal(ChargeStatus.Paid, e.ChargeStatus);
                Assert.Equal(ChargeOrigin.Migration, e.Origin);
                Assert.Equal(PaymentOrigin.Migration, e.PaymentOrigin);
                Assert.Null(e.PaidAmount);
                Assert.Null(e.PaidAt);
            });
            Assert.Equal(EnrollmentStatus.Active, imported.Single(e => e.Name.EndsWith("current")).Status);
            Assert.Equal(EnrollmentStatus.Expired, imported.Single(e => e.Name.EndsWith("expired")).Status);
            var future = imported.Single(e => e.Name.EndsWith("future"));
            Assert.Equal(EnrollmentStatus.Active, future.Status);
            Assert.True(future.StartDate > today);
            var studentId = db.Students.Single(s => s.Name == "Synthetic Actuar future").Id;
            var enrollments = new EnrollmentRepository(db);
            Assert.Null(enrollments.GetActiveByStudentAsync(studentId, factory.EnabledGym, future.StartDate.AddDays(-1)).GetAwaiter().GetResult());
            Assert.NotNull(enrollments.GetActiveByStudentAsync(studentId, factory.EnabledGym, future.StartDate).GetAwaiter().GetResult());
            Assert.Null(enrollments.GetActiveByStudentAsync(studentId, factory.EnabledGym, future.EndDate).GetAwaiter().GetResult());
            Assert.Equal(3, db.Students.Count(s => s.Name.StartsWith("Synthetic Actuar ")));
            Assert.Equal(3, db.Charges.Count());
            Assert.Empty(db.PhysicalAccessCredentials);
            Assert.Empty(db.FinancialAuditLogs.Where(log => log.Action == FinancialAuditAction.PaymentConfirmed));
        });
    }

    [Fact]
    public async Task ActuarPaidFinancialBatchRequiresUniqueOriginalEvidenceBeforeRelease()
    {
        await using var factory = new TestApi();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var sessionResponse = await client.PostAsJsonAsync("/api/migrations", new
        {
            name = "Actuar synthetic evidence check", sourceNamespace = "actuar"
        });
        Assert.Equal(HttpStatusCode.Created, sessionResponse.StatusCode);
        var sessionId = (await sessionResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        async Task Stage(int type, object[] rows)
        {
            var response = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/preview", new { entityType = type, rows });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
            var batchId = preview.GetProperty("batchId").GetGuid();
            var decisions = preview.GetProperty("rows").EnumerateArray().Select(row => new
            {
                rowNumber = row.GetProperty("rowNumber").GetInt32(),
                action = "ImportNew",
                financialStateResolution = row.TryGetProperty("requiresFinancialResolution", out var conflict) && conflict.GetBoolean()
                    ? "UseFinancialFile" : null
            }).ToArray();
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(
                $"/api/migrations/{sessionId}/batches/{batchId}/confirm",
                new { fingerprint = preview.GetProperty("fingerprint").GetString(), decisions })).StatusCode);
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await Stage(1, [new { rowNumber = 2, externalId = "student-evidence", name = "Synthetic Student" }]);
        await Stage(2, [new { rowNumber = 2, externalId = "plan-evidence", name = "Synthetic Plan", price = "100,00", durationMonths = "1", billingCycle = "monthly" }]);
        await Stage(3, [new
        {
            rowNumber = 2, externalId = "enrollment-evidence", studentExternalId = "student-evidence",
            planExternalId = "plan-evidence", name = "Synthetic Plan", price = "100,00",
            durationMonths = "1", billingCycle = "monthly",
            startDate = today.AddDays(-1).ToString("yyyy-MM-dd"),
            endDate = today.AddDays(29).ToString("yyyy-MM-dd"), chargeState = "Pending"
        }]);
        await Stage(4, [new
        {
            rowNumber = 2, externalId = "financial-evidence", studentExternalId = "student-evidence",
            enrollmentExternalId = "enrollment-evidence", chargeState = "Paid"
        }]);

        var release = await client.PostAsJsonAsync($"/api/migrations/{sessionId}/release", new { });
        Assert.Equal(HttpStatusCode.Conflict, release.StatusCode);
        factory.WithDb(db =>
        {
            Assert.Empty(db.MigrationExternalReferences.Where(reference => reference.SourceNamespace == "actuar"));
            Assert.Empty(db.Students.Where(student => student.Name == "Synthetic Student"));
            Assert.Empty(db.Charges.Where(charge => charge.Origin == ChargeOrigin.Migration));
        });
    }
}
