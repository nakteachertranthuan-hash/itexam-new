using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Exams;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class ExamGeminiDrawioGradingTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task ConnectionCheckUsesTheConfiguredEndpointAndOnlySendsSyntheticData(bool openRouter)
        {
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                sends++;
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo(openRouter
                    ? "https://router.example/v1/chat/completions"
                    : "https://google.example/v1beta/models/test-model:generateContent"));
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(openRouter ? request.Headers.Authorization.ToString() : request.Headers.GetValues("x-goog-api-key").Single(),
                    Is.EqualTo(openRouter ? "Bearer fake-api-key" : "fake-api-key"));
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                var parts = (JArray)body.SelectToken(openRouter ? "messages[0].content" : "contents[0].parts");
                Assert.That(parts.Count, Is.EqualTo(1));
                Assert.That((string)parts[0]["text"], Is.EqualTo(AiConnectionProbe.Prompt));
                Assert.That(body.SelectToken(openRouter ? "response_format.json_schema.schema" : "generationConfig.responseSchema"), Is.Not.Null);
                if (openRouter)
                    return OpenRouterResponse("stop", "{\"results\":[]}");
                return Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
                {
                    candidates = new[] { new { finishReason = "STOP", content = new { parts = new[]
                    {
                        new { text = "Thinking", thought = true }, new { text = "{\"results\":[]}", thought = false }
                    } } } }
                }));
            })))
            {
                var result = openRouter
                    ? await new OpenRouterHttpClient(http, "fake-api-key", "vendor/test-model", "https://router.example/v1").CheckConnectionAsync(null)
                    : await new GeminiHttpClient(http, "fake-api-key", "test-model", "https://google.example/v1beta").CheckConnectionAsync(null);
                Assert.That(result.Configured && result.Ok, Is.True);
                Assert.That(result.Model, Is.EqualTo(openRouter ? "vendor/test-model" : "test-model"));
                Assert.That(result.HttpStatus, Is.EqualTo(200));
                Assert.That(result.ElapsedMs, Is.GreaterThanOrEqualTo(0));
                Assert.That(result.Error, Is.Null);
                Assert.That(sends, Is.EqualTo(1));
            }
        }

        [TestCase(false, 403, "không có quyền")]
        [TestCase(true, 429, "hạn mức")]
        [TestCase(true, 402, "số dư")]
        public async Task ConnectionCheckShowsHttpErrorsButRedactsBothKeys(bool openRouter, int status, string hint)
        {
            const string key = "fake-api-key";
            const string otherKey = "other-fake+key";
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(_ =>
            {
                sends++;
                return Task.FromResult(Response((HttpStatusCode)status, JsonConvert.SerializeObject(new
                {
                    error = new { message = "Provider error: " + key + " " + Uri.EscapeDataString(otherKey) + new string('x', 500) }
                })));
            })))
            {
                var result = openRouter
                    ? await new OpenRouterHttpClient(http, key, null, null, shareQuota: true).CheckConnectionAsync(otherKey)
                    : await new GeminiHttpClient(http, key, null, null, shareQuota: true).CheckConnectionAsync(otherKey);
                Assert.That(result.Ok, Is.False);
                Assert.That(result.HttpStatus, Is.EqualTo(status));
                Assert.That(result.Hint, Does.Contain(hint));
                Assert.That(result.Error, Does.StartWith("Provider error: [đã ẩn] [đã ẩn]"));
                Assert.That(JsonConvert.SerializeObject(result), Does.Not.Contain(key).And.Not.Contain(Uri.EscapeDataString(otherKey)));
                Assert.That(result.Error.Length, Is.LessThanOrEqualTo(400));
                Assert.That(sends, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task ConnectionCheckTimesOutIndependentlyOfAnotherProvider()
        {
            using (var slow = new HttpClient(new FakeHttp(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new AssertionException("The request must be cancelled.");
            })))
            using (var fast = new HttpClient(new FakeHttp(_ => Task.FromResult(OpenRouterResponse("stop", "{\"results\":[]}")))))
            {
                var results = await Task.WhenAll(
                    new GeminiHttpClient(slow, "fake-api-key", null, null).CheckConnectionAsync(null, TimeSpan.FromMilliseconds(100)),
                    new OpenRouterHttpClient(fast, "other-fake-api-key", null, null).CheckConnectionAsync(null));
                Assert.That(results[0].Ok, Is.False);
                Assert.That(results[0].HttpStatus, Is.Null);
                Assert.That(results[0].Hint, Does.Contain("Hết thời gian"));
                Assert.That(results[1].Ok, Is.True);
            }
        }

        [Test]
        public async Task ConnectionCheckSkipsMissingKeysAndRedactsModelWhenConfigurationIsInvalid()
        {
            using (var http = new HttpClient(new FakeHttp(_ => throw new AssertionException("Unconfigured client sent a request."))))
            {
                var missing = await new GeminiHttpClient(http, null, null, null).CheckConnectionAsync(null);
                Assert.That(missing.Configured || missing.Ok, Is.False);
                Assert.That(missing.Hint, Does.Contain("Gemini:ApiKey"));
                Assert.That(missing.HttpStatus, Is.Null);

                const string key = "secret-looking-key";
                var invalid = await new OpenRouterHttpClient(http, key, key, null).CheckConnectionAsync(null);
                Assert.That(invalid.Configured || invalid.Ok, Is.False);
                Assert.That(invalid.Model, Is.EqualTo("[đã ẩn]"));
            }
        }

        [Test]
        public async Task ConnectionCheckReportsInvalidContentAndTransportErrorsWithoutRawBodiesOrExceptions()
        {
            using (var invalid = new HttpClient(new FakeHttp(_ => Task.FromResult(OpenRouterResponse("stop", "provider output")))))
            using (var unavailable = new HttpClient(new FakeHttp(_ => throw new HttpRequestException("private network details"))))
            {
                var protocol = await new OpenRouterHttpClient(invalid, "fake-api-key", null, null).CheckConnectionAsync(null);
                Assert.That(protocol.Ok, Is.False);
                Assert.That(protocol.HttpStatus, Is.EqualTo(200));
                Assert.That(protocol.Hint, Does.Contain("JSON"));
                Assert.That(protocol.Error, Is.Null);
                var network = await new GeminiHttpClient(unavailable, "fake-api-key", null, null).CheckConnectionAsync(null);
                Assert.That(network.Ok, Is.False);
                Assert.That(network.HttpStatus, Is.Null);
                Assert.That(network.Hint, Does.Contain("DNS"));
                Assert.That(network.Error, Is.Null);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OpenRouterSendsStructuredDrawioAndSheetsRequestsAndReadsSuggestions(bool sheets)
        {
            var drawings = sheets ? Sheets(2) : Drawings(2);
            string idKey = sheets ? "id" : "fileName";
            if (sheets)
                drawings[0].Evidence = "[{\"cell\":\"2026-05-01T00:00:00Z\"}]";
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/chat/completions"));
                Assert.That(request.Headers.Authorization.ToString(), Is.EqualTo("Bearer router-key"));
                Assert.That(request.Headers.Contains("x-goog-api-key"), Is.False);
                var payload = JObject.Parse(await request.Content.ReadAsStringAsync());
                Assert.That((string)payload["model"], Is.EqualTo("google/gemini-3.5-flash"));
                Assert.That((int)payload["max_tokens"], Is.EqualTo(8192));
                Assert.That((bool)payload.SelectToken("reasoning.enabled"), Is.False);
                Assert.That((bool)payload["provider"]["require_parameters"], Is.True);
                Assert.That((string)payload["response_format"]["type"], Is.EqualTo("json_schema"));
                var format = payload["response_format"]["json_schema"];
                Assert.That((bool)format["strict"], Is.True);
                var schema = (JObject)format["schema"];
                var objects = schema.DescendantsAndSelf().OfType<JObject>().Where(node => (string)node["type"] == "object").ToList();
                Assert.That(objects.Count, Is.EqualTo(sheets ? 3 : 2));
                Assert.That(objects.All(node => (bool?)node["additionalProperties"] == false), Is.True);
                Assert.That(schema.SelectToken("properties.results.items.properties." + idKey), Is.Not.Null);
                var parts = (JArray)payload.SelectToken("messages[0].content");
                Assert.That(parts.Count, Is.EqualTo(sheets ? 3 : 5));
                Assert.That((string)parts[0]["type"], Is.EqualTo("text"));
                Assert.That((string)JObject.Parse((string)parts[1]["text"])[idKey], Is.EqualTo(drawings[0].Row.FileName));
                if (sheets)
                {
                    Assert.That(parts.All(part => (string)part["type"] == "text"), Is.True);
                    Assert.That((string)parts[1]["text"], Does.Contain("2026-05-01T00:00:00Z"));
                }
                else
                {
                    Assert.That((string)parts[2]["type"], Is.EqualTo("image_url"));
                    Assert.That((string)parts[2]["image_url"]["url"], Is.EqualTo("data:image/png;base64,AQ=="));
                }
                var row = new JObject { [idKey] = drawings[0].Row.FileName, ["score"] = 2.25m, ["feedback"] = "Đúng" };
                if (sheets)
                    row["items"] = JArray.Parse("[{\"criterion\":\"Công thức\",\"score\":2.25}]");
                return OpenRouterResponse("stop", new JObject { ["results"] = new JArray(row) }.ToString(Formatting.None));
            })))
            {
                var result = await new OpenRouterHttpClient(http, "router-key", null, null).GradeAsync(drawings);
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.Success));
                var grade = result.Results.Single();
                Assert.That(grade.FileName, Is.EqualTo(drawings[0].Row.FileName));
                Assert.That(grade.Score, Is.EqualTo(2.25m));
                Assert.That(grade.Feedback, Is.EqualTo(sheets ? "Đúng\nCông thức: 2.25" : "Đúng"));
            }
        }

        [TestCase("length", "{", nameof(GeminiBatchStatus.OutputTruncated))]
        [TestCase("length", null, nameof(GeminiBatchStatus.OutputTruncated))]
        [TestCase("stop", "{", nameof(GeminiBatchStatus.Failed))]
        [TestCase("stop", "{\"results\":[]} trailing", nameof(GeminiBatchStatus.Failed))]
        public async Task OpenRouterDistinguishesTruncationFromMalformedJson(string reason, string content, string expected)
        {
            using (var http = new HttpClient(new FakeHttp(_ => Task.FromResult(OpenRouterResponse(reason, content)))))
                Assert.That((await new OpenRouterHttpClient(http, "router-key", null, null).GradeAsync(Sheets(1))).Status.ToString(),
                    Is.EqualTo(expected));
        }

        [TestCase(429, nameof(GeminiBatchStatus.RateLimited))]
        [TestCase(413, nameof(GeminiBatchStatus.PayloadTooLarge))]
        public async Task OpenRouterMapsHttpErrorsAndPreservesRetryAfter(int status, string expected)
        {
            using (var http = new HttpClient(new FakeHttp(request =>
            {
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://router.example/custom/v1/chat/completions"));
                var response = Response((HttpStatusCode)status, "{}");
                if (status == 429)
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(18));
                return Task.FromResult(response);
            })))
            {
                var result = await new OpenRouterHttpClient(http, "router-key", "vendor/model", "https://router.example/custom/v1/")
                    .GradeAsync(Drawings(1));
                Assert.That(result.Status.ToString(), Is.EqualTo(expected));
                Assert.That(result.RetryAfter, Is.EqualTo(status == 429 ? TimeSpan.FromSeconds(18) : (TimeSpan?)null));
            }
        }

        [TestCase("/responses/")]
        [TestCase("/chat/completions")]
        public async Task OpenRouterNormalizesFullEndpointUrlsForGrading(string suffix)
        {
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://router.example/custom/v1/chat/completions"));
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                Assert.That((bool)body.SelectToken("reasoning.enabled"), Is.False);
                return OpenRouterResponse("stop", "{\"results\":[]}");
            })))
            {
                var client = new OpenRouterHttpClient(http, "router-key", "openrouter/free", "https://router.example/custom/v1" + suffix);
                Assert.That((await client.GradeAsync(Sheets(1))).Status, Is.EqualTo(GeminiBatchStatus.Success));
            }
        }

        [TestCase(null)]
        [TestCase("true")]
        public async Task OpenRouterDisablesReasoningByDefaultUnlessConfiguredOtherwise(string reasoning)
        {
            var settings = new NameValueCollection
            {
                ["OpenRouter:ApiKey"] = "router-key",
                ["OpenRouter:Model"] = "vendor/another-model",
                ["OpenRouter:Reasoning"] = reasoning
            };
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                if (reasoning == "true")
                    Assert.That(body["reasoning"], Is.Null);
                else
                    Assert.That((bool)body.SelectToken("reasoning.enabled"), Is.False);
                return OpenRouterResponse("stop", "{\"results\":[]}");
            })))
            {
                var result = await new OpenRouterHttpClient(http, settings).GradeAsync(Sheets(1));
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.Success));
            }
        }

        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        [TestCase(false, true, false)]
        [TestCase(false, false, false)]
        public async Task OpenRouterRetriesOnlyOnceWithoutReasoningOnARelevantBadRequest(bool probe, bool mentionsReasoning, bool succeeds)
        {
            JObject firstBody = null;
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                sends++;
                if (sends == 1)
                {
                    Assert.That((bool)body.SelectToken("reasoning.enabled"), Is.False);
                    firstBody = body;
                    firstBody.Remove("reasoning");
                }
                else
                    Assert.That(JToken.DeepEquals(body, firstBody), Is.True);

                return sends == 2 && succeeds ? OpenRouterResponse("stop", "{\"results\":[]}") :
                    Response(HttpStatusCode.BadRequest, mentionsReasoning
                        ? "{\"error\":{\"message\":\"Unsupported parameter: Reasoning\"}}"
                        : "{\"error\":{\"message\":\"Unsupported schema\"}}");
            })))
            {
                var client = new OpenRouterHttpClient(http, "router-key", "vendor/another-model", null);
                if (probe)
                    Assert.That((await client.CheckConnectionAsync(null)).Ok, Is.EqualTo(succeeds));
                else
                    Assert.That((await client.GradeAsync(Sheets(1))).Status,
                        Is.EqualTo(succeeds ? GeminiBatchStatus.Success : GeminiBatchStatus.InvalidRequest));
                Assert.That(sends, Is.EqualTo(mentionsReasoning ? 2 : 1));
            }
        }

        [TestCase("No endpoints found that support the requested parameters", true)]
        [TestCase("Model not found", false)]
        public async Task OpenRouterRetriesRoutingRejectionsButNotMissingModels(string message, bool retries)
        {
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                if (++sends == 1)
                {
                    Assert.That((bool)body.SelectToken("reasoning.enabled"), Is.False);
                    return Response(HttpStatusCode.NotFound, JsonConvert.SerializeObject(new { error = new { message } }));
                }
                Assert.That(body["reasoning"], Is.Null);
                return OpenRouterResponse("stop", "{\"results\":[]}");
            })))
            {
                var result = await new OpenRouterHttpClient(http, "router-key", "vendor/model", null).GradeAsync(Sheets(1));
                Assert.That(result.Status, Is.EqualTo(retries ? GeminiBatchStatus.Success : GeminiBatchStatus.Unavailable));
                Assert.That(sends, Is.EqualTo(retries ? 2 : 1));
            }
        }

        [TestCase(200, true, "ảnh thử nghiệm")]
        [TestCase(404, false, "hỗ trợ ảnh")]
        [TestCase(402, false, "số dư")]
        public async Task OpenRouterDrawioConnectionChecksImageSupportAndReportsCredits(int status, bool ok, string hint)
        {
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                Assert.That((string)body.SelectToken("messages[0].content[1].type"), Is.EqualTo("image_url"));
                Assert.That((string)body.SelectToken("messages[0].content[1].image_url.url"), Does.StartWith("data:image/png;base64,"));
                Assert.That((bool)body.SelectToken("reasoning.enabled"), Is.False);
                return ok ? OpenRouterResponse("stop", "{\"results\":[]}") : Response((HttpStatusCode)status, "{}");
            })))
            {
                var client = new OpenRouterHttpClient(http, "router-key", "nvidia/nemotron-3.5-super-vl:free", null);
                var result = await client.CheckConnectionAsync(null, sheets: false);
                Assert.That(result.Ok, Is.EqualTo(ok));
                Assert.That(result.HttpStatus, Is.EqualTo(status));
                Assert.That(result.Hint, Does.Contain(hint));
            }
        }

        [Test]
        public async Task OpenRouterSharesRateLimitAcrossClientInstances()
        {
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(_ =>
            {
                sends++;
                var response = Response((HttpStatusCode)429, "{}");
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
                return Task.FromResult(response);
            })))
            {
                var first = new OpenRouterHttpClient(http, "router-key", null, null, shareQuota: true);
                var second = new OpenRouterHttpClient(http, "router-key", null, null, shareQuota: true);
                Assert.That((await first.GradeAsync(Sheets(1))).Status, Is.EqualTo(GeminiBatchStatus.RateLimited));
                var blocked = await second.GradeAsync(Sheets(1));
                Assert.That(blocked.Status, Is.EqualTo(GeminiBatchStatus.RateLimited));
                Assert.That(blocked.RetryAfter, Is.GreaterThan(TimeSpan.Zero));
                Assert.That(sends, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task OpenRouterPropagatesCallerCancellation()
        {
            var started = new TaskCompletionSource<bool>();
            using (var http = new HttpClient(new FakeHttp(async (_, token) =>
            {
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                return OpenRouterResponse("stop", "{}");
            })))
            using (var cancel = new CancellationTokenSource())
            {
                var grading = new OpenRouterHttpClient(http, "router-key", null, null).GradeAsync(Sheets(1), cancel.Token);
                await started.Task;
                cancel.Cancel();
                Assert.CatchAsync<OperationCanceledException>(async () => await grading);
            }
        }

        [TestCase("router-key", "vendor/model", true, "vendor/model")]
        [TestCase("router-key", null, true, "google/gemini-3.5-flash")]
        [TestCase(" ", "vendor/model", false, "gemini-custom")]
        [TestCase(null, null, false, "gemini-custom")]
        public void OpenRouterTakesPrecedenceOnlyWithAConfiguredKey(string routerKey, string routerModel, bool openRouter, string expectedModel)
        {
            var settings = new NameValueCollection
            {
                ["Gemini:ApiKey"] = "google-key",
                ["Gemini:Model"] = "gemini-custom",
                ["OpenRouter:ApiKey"] = routerKey,
                ["OpenRouter:Model"] = routerModel
            };
            var client = GradingClient.Create(settings);
            Assert.That(client, Is.TypeOf(openRouter ? typeof(OpenRouterHttpClient) : typeof(GeminiHttpClient)));
            Assert.That(client.Configured, Is.True);
            Assert.That(client.Model, Is.EqualTo(expectedModel));
        }

        private static HttpResponseMessage OpenRouterResponse(string reason, string content) =>
            Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
            {
                choices = new[] { new { finish_reason = reason, message = new { content, reasoning = "Not the JSON result" } } }
            }));

        [Test]
        public async Task AwaitsScopedExamFinalizationBeforeSelectingLatestSubmissions()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 1, SchoolId = 10, SubjectId = 2 };
            var expired = new ExamAttempt { Id = 7, ExamId = 4, Status = ExamAttemptStatus.Doing, ExpiresAt = DateTime.Now.AddMinutes(-5) };
            var allowFinalization = new TaskCompletionSource<bool>();
            var service = new ExamGeminiDrawioGradingService(null, null, null, async (examId, owner, _) =>
            {
                Assert.That(examId, Is.EqualTo(expired.ExamId));
                Assert.That(owner, Is.SameAs(teacher));
                await allowFinalization.Task;
                expired.Status = ExamAttemptStatus.TimeoutSubmitted;
                return 1;
            });
            bool loaded = false;
            var pending = service.LoadAfterExpirySweepAsync(4, teacher, () =>
            {
                loaded = true;
                return Task.FromResult(ExamWorkflowService.FinalizedResultAttempts(new[] { expired }.AsQueryable()).ToList());
            });
            Assert.That(loaded, Is.False);
            allowFinalization.SetResult(true);
            Assert.That(await pending, Is.EqualTo(new[] { expired }));
        }

        [Test]
        public void PickerIncludesAnExpiredPinnedSheetsQuestionBeforeManualGradingIsSet()
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0);
            var exam = new Exam { Id = 4, SchoolId = 10 };
            var student = new AppUser { Id = 7, SchoolId = 10, ClassId = 20, Role = UserRole.Student };
            ExamAttempt Attempt(int id, int classId, DateTime expiresAt)
            {
                var question = new ExamQuestion { QuestionId = id, Score = 3, Question = new Question
                {
                    Id = id, QuestionType = QuestionType.CloudPractice, OptionsJson = "{\"appType\":2}"
                } };
                return new ExamAttempt
                {
                    Id = id, Exam = exam, ExamId = exam.Id, Student = student, StudentId = student.Id, ClassId = classId,
                    Status = ExamAttemptStatus.Doing, ExpiresAt = expiresAt,
                    Answers = new[] { ExamWorkflowService.NewPinnedAnswer(id, question, expiresAt) }
                };
            }
            var expired = Attempt(1, 20, now.AddSeconds(-31));
            var inGrace = Attempt(2, 20, now.AddSeconds(-30));
            var otherClass = Attempt(3, 21, now.AddMinutes(-1));
            var attempts = new[] { expired, inGrace, otherClass }.AsQueryable();
            var answer = expired.Answers.Single();
            Assert.That(answer.RequiresManualGrading, Is.False);
            Assert.That(ExamWorkflowService.CanSweepExpired(expired, now), Is.True);
            Assert.That(ExamWorkflowService.CanSweepExpired(inGrace, now), Is.False);
            Assert.That(ExamGeminiDrawioGradingService.SheetsQuestionCandidates(attempts, 4, 20, 10, now),
                Is.EqualTo(new[] { answer }));
            expired.Status = ExamAttemptStatus.TimeoutSubmitted;
            answer.RequiresManualGrading = true;
            Assert.That(ExamGeminiDrawioGradingService.SheetsQuestionCandidates(attempts, 4, 20, 10, now),
                Is.EqualTo(new[] { answer }));
        }

        [Test]
        public void SavingGradesRequiresWritableSubjectScopeNotJustHistoricalReadAccess()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 1, SchoolId = 10, SubjectId = 1 };
            var archivedClass = new SchoolClass { Id = 20, SchoolId = 10, IsActive = false };
            var activeClass = new SchoolClass { Id = 21, SchoolId = 10, IsActive = true };
            var exams = new[]
            {
                new Exam { Id = 1, SchoolId = 10, SubjectId = 1 },
                new Exam { Id = 2, SchoolId = 10, SubjectId = 2 }
            }.AsQueryable();
            var archived = new[]
            {
                new TeacherClassAssignment { TeacherId = 1, ClassId = 20, SchoolClass = archivedClass, SubjectId = 1 },
                new TeacherClassAssignment { TeacherId = 1, ClassId = 20, SchoolClass = archivedClass, SubjectId = 2 }
            };
            var active = new TeacherClassAssignment { TeacherId = 1, ClassId = 21, SchoolClass = activeClass, SubjectId = 2 };

            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, archived.AsQueryable(), teacher, 2, 20).Count(), Is.EqualTo(1));
            Assert.That(ExamGeminiDrawioGradingService.WritableSelections(exams, archived.AsQueryable(), teacher, 2, 20, 1), Is.Empty);
            Assert.That(ExamGeminiDrawioGradingService.WritableSelections(exams, archived.AsQueryable(), teacher, 1, 20, 1).Count(), Is.EqualTo(1));
            Assert.That(ExamGeminiDrawioGradingService.WritableSelections(exams, archived.Append(active).AsQueryable(), teacher, 2, 20, 1).Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task GradesOneClassInOneCallAndMatchesReorderedResultsByFileName()
        {
            var drawings = Drawings(35);
            var client = new FakeClient(batch => Success(batch.Reverse(), d => d.Row.AttemptId / 10m));
            var preview = await Service(client).GradeDrawingsAsync(drawings);
            Assert.That(client.Calls.Select(call => call.Length), Is.EqualTo(new[] { 35 }));
            Assert.That(preview.Rows.Select(r => r.Score), Is.EqualTo(Enumerable.Range(0, 35).Select(i => i / 10m)));
            Assert.That(preview.QuotaExhausted, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RetriesOnlyMissingDrawingsInSmallerBatches(bool partial)
        {
            var drawings = Drawings(12);
            var client = new FakeClient(batch => batch.Count == 12
                ? partial ? Success(batch.Take(3)) : new GeminiBatchResult()
                : Success(batch));
            var waits = new List<TimeSpan>();
            var preview = await Service(client, waits).GradeDrawingsAsync(drawings);
            var expected = partial ? new[] { 12, 5, 4 } : new[] { 12, 5, 5, 2 };
            Assert.That(client.Calls.Select(call => call.Length), Is.EqualTo(expected));
            Assert.That(client.Calls.Skip(1).SelectMany(call => call),
                Is.EqualTo(drawings.Skip(partial ? 3 : 0).Select(d => d.Row.FileName)));
            Assert.That(waits.Count, Is.EqualTo(expected.Length - 1));
            Assert.That(preview.Rows.All(r => r.Score == 2), Is.True);
        }

        [Test]
        public async Task SplitsOversizedFallbackBatchesUntilIndividualDrawingsCanBeGraded()
        {
            var drawings = Drawings(10);
            var client = new FakeClient(batch => batch.Count == 1 ? Success(batch)
                : new GeminiBatchResult { Status = GeminiBatchStatus.PayloadTooLarge });
            var preview = await Service(client).GradeDrawingsAsync(drawings);
            Assert.That(client.Calls[0].Length, Is.EqualTo(10));
            Assert.That(client.Calls[1].Length, Is.EqualTo(5));
            Assert.That(client.Calls.Where(c => c.Length == 1).Select(c => c[0]),
                Is.EqualTo(drawings.Select(d => d.Row.FileName)));
            Assert.That(preview.Rows.All(r => r.Score == 2), Is.True);
        }

        [Test]
        public async Task OpenRouterRetriesOnlyTheOmittedDrawingGradesOnce()
        {
            var drawings = Drawings(5);
            var calls = new List<string[]>();
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                var ids = ((JArray)body.SelectToken("messages[0].content")).Skip(1)
                    .Where(part => (string)part["type"] == "text")
                    .Select(part => (string)JObject.Parse((string)part["text"])["fileName"]).ToArray();
                calls.Add(ids);
                var results = ids.Take(calls.Count == 1 ? 3 : 1)
                    .Select(id => new { fileName = id, score = 2, feedback = "Đúng" });
                return OpenRouterResponse("stop", JsonConvert.SerializeObject(new { results }));
            })))
            {
                var client = new OpenRouterHttpClient(http, "router-key", null, null);
                var preview = await Service(client).GradeDrawingsAsync(drawings);
                Assert.That(calls.Count, Is.EqualTo(2));
                Assert.That(calls[0], Is.EqualTo(drawings.Select(drawing => drawing.Row.FileName)));
                Assert.That(calls[1], Is.EqualTo(drawings.Skip(3).Select(drawing => drawing.Row.FileName)));
                Assert.That(preview.Rows.Take(4).All(row => row.Score == 2), Is.True);
                Assert.That(preview.Rows.Last().Score, Is.Null);
            }
        }

        [Test]
        public async Task SplitsTruncatedDrawioFallbackBatches()
        {
            var drawings = Drawings(6);
            var client = new FakeClient(batch => batch.Count > 2
                ? new GeminiBatchResult { Status = GeminiBatchStatus.OutputTruncated }
                : Success(batch));
            var preview = await Service(client).GradeDrawingsAsync(drawings);
            Assert.That(client.Calls.Select(call => call.Length), Is.EqualTo(new[] { 6, 3, 1, 2, 3, 1, 2 }));
            Assert.That(preview.Rows.All(r => r.Score == 2), Is.True);
        }

        [Test]
        public async Task IdentifiesAnOversizedInlinePayloadWithoutAnHttpRequest()
        {
            var drawings = Drawings(5);
            var bytes = new byte[4 * 1024 * 1024];
            foreach (var drawing in drawings)
                drawing.Image = bytes;
            using (var http = new HttpClient(new FakeHttp(_ => throw new AssertionException("Oversized payload reached HTTP."))))
            {
                var result = await new GeminiHttpClient(http, "test-key", null, null).GradeAsync(drawings);
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.PayloadTooLarge));
            }
        }

        [Test]
        public async Task RateLimitBackoffRetainsEarlierGradesAndStopsSendingLaterBatches()
        {
            var drawings = Drawings(14);
            var waits = new List<TimeSpan>();
            var client = new FakeClient(batch =>
            {
                if (batch.Count == drawings.Count) return Success(batch.Take(1));
                if (batch[0] == drawings[1]) return Success(batch);
                return new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited, RetryAfter = TimeSpan.FromSeconds(5) };
            });
            var preview = await Service(client, waits).GradeDrawingsAsync(drawings);
            Assert.That(preview.QuotaExhausted, Is.True);
            Assert.That(preview.Rows.Take(6).All(r => r.Score == 2), Is.True);
            Assert.That(preview.Rows.Skip(6).All(r => r.Score == null && r.Message.Contains("hết hạn mức")), Is.True);
            Assert.That(waits.Select(t => t.TotalSeconds), Is.EqualTo(new[] { 2d, 2d, 5d, 8d }));
            Assert.That(client.Calls.Select(call => call.Length), Is.EqualTo(new[] { 14, 5, 5, 5, 5 }));
        }

        [Test]
        public async Task RateLimitCanRecoverWithoutSplittingTheWholeClass()
        {
            var drawings = Drawings(4);
            int call = 0;
            var client = new FakeClient(batch => ++call == 1
                ? new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited }
                : Success(batch));
            var waits = new List<TimeSpan>();
            var preview = await Service(client, waits).GradeDrawingsAsync(drawings);
            Assert.That(waits.Single(), Is.EqualTo(TimeSpan.FromSeconds(4)));
            Assert.That(client.Calls.Select(c => c.Length), Is.EqualTo(new[] { 4, 4 }));
            Assert.That(preview.Rows.All(r => r.Score == 2), Is.True);
        }

        [Test]
        public async Task MissingImageIsNeverSentAndAnEmptyBatchDoesNotUseQuota()
        {
            var drawings = Drawings(2);
            drawings[0].Image = null;
            var client = new FakeClient(batch => Success(batch));
            var service = Service(client);
            var preview = await service.GradeDrawingsAsync(drawings);
            Assert.That(preview.Rows[0].Score, Is.Null);
            Assert.That(preview.Rows[0].Message, Does.Contain("Không có ảnh PNG"));
            Assert.That(client.Calls.Single(), Is.EqualTo(new[] { drawings[1].Row.FileName }));
            Assert.That((await service.GradeDrawingsAsync(new[] { drawings[0] })).Rows.Single().Score, Is.Null);
            Assert.That((await service.GradeDrawingsAsync(Array.Empty<GeminiDrawing>())).Rows, Is.Empty);
            Assert.That(client.Calls.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task RejectsDuplicateUnknownAndInvalidSuggestionsInsteadOfGuessingScores()
        {
            var drawings = Drawings(4);
            var client = new FakeClient(batch => new GeminiBatchResult
            {
                Status = GeminiBatchStatus.Success,
                Results = new List<GeminiGradeSuggestion>
                {
                    Suggest(drawings[0], 2), Suggest(drawings[0], 3), Suggest(drawings[1], 10.001m),
                    Suggest(drawings[2], 3.0001m), Suggest(drawings[3], 2, new string('a', 2001)),
                    new GeminiGradeSuggestion { FileName = "unknown.png", Score = 0, Feedback = "unknown" }
                }
            });
            var preview = await Service(client).GradeDrawingsAsync(drawings);
            Assert.That(preview.Rows[2].Score, Is.EqualTo(3m));
            Assert.That(preview.Rows.Where((r, i) => i != 2).All(r => r.Score == null && !string.IsNullOrEmpty(r.Message)), Is.True);
            Assert.That(client.Calls.Select(c => c.Length), Is.EqualTo(new[] { 4, 2, 1 }));
            Assert.That(ExamGeminiDrawioGradingService.GradeError(0, "", 10), Is.Null);
            Assert.That(ExamGeminiDrawioGradingService.GradeError(-1, "", 10), Is.Not.Null);
            Assert.That(ExamGeminiDrawioGradingService.GradeError(null, "", 10), Is.Not.Null);
        }

        [Test]
        public void ResumeUsesManualGradeStampEvenWhenEarnedScoreIsZeroAndUsesPinnedRubric()
        {
            var answer = new ExamAttemptAnswer
            {
                RequiresManualGrading = true, QuestionTypeAtStart = QuestionType.CloudPractice,
                OptionsJsonAtStart = "{\"appType\":4}", AnswerKeyJsonAtStart = "{\"rubric\":\"Tiêu chí gốc\"}",
                Question = new Question { AnswerKeyJson = "{\"rubric\":\"Tiêu chí đã sửa\"}" }
            };
            Assert.That(ExamGeminiDrawioGradingService.IsEligibleAnswer(answer, true), Is.True);
            Assert.That(ExamGeminiDrawioGradingService.Criteria(answer, "Tiêu chí bổ sung"), Is.EqualTo("Tiêu chí gốc\nTiêu chí bổ sung"));
            answer.ManualGradedAt = DateTime.Now;
            Assert.That(ExamGeminiDrawioGradingService.IsEligibleAnswer(answer, true), Is.False);
            Assert.That(ExamGeminiDrawioGradingService.IsEligibleAnswer(answer, false), Is.True);
            answer.OptionsJsonAtStart = "{\"appType\":1}";
            Assert.That(ExamGeminiDrawioGradingService.IsEligibleAnswer(answer, false), Is.False);
            answer.AnswerKeyJsonAtStart = null;
            Assert.That(ExamGeminiDrawioGradingService.Criteria(answer, "Dùng tiêu chí bổ sung"), Is.EqualTo("Dùng tiêu chí bổ sung"));
        }

        [Test]
        public async Task SendsLabeledImagesWithStructuredSchemaAndKeepsKeyOutOfContentAndResponse()
        {
            const string fakeKey = "fake-gemini-key-for-test";
            var drawings = Drawings(2);
            var structured = JsonConvert.SerializeObject(new
            {
                results = new[] { Suggest(drawings[0], 2.125m), Suggest(drawings[1], 3, "echo " + fakeKey) }
                    .Select(r => new { fileName = r.FileName, score = r.Score, feedback = r.Feedback })
            });
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                Assert.That(request.RequestUri.ToString(),
                    Is.EqualTo("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent"));
                Assert.That(request.Headers.GetValues("x-goog-api-key"), Is.EqualTo(new[] { fakeKey }));
                var raw = await request.Content.ReadAsStringAsync();
                Assert.That(raw, Does.Not.Contain(fakeKey));
                var payload = JObject.Parse(raw);
                Assert.That((string)payload.SelectToken("generationConfig.responseMimeType"), Is.EqualTo("application/json"));
                Assert.That((string)payload.SelectToken("generationConfig.responseSchema.properties.results.items.properties.score.type"), Is.EqualTo("NUMBER"));
                var parts = (JArray)payload.SelectToken("contents[0].parts");
                Assert.That(parts.Count, Is.EqualTo(5));
                Assert.That((string)JObject.Parse((string)parts[1]["text"])["fileName"], Is.EqualTo(drawings[0].Row.FileName));
                Assert.That((string)parts[2]["inlineData"]["mimeType"], Is.EqualTo("image/png"));
                Assert.That((string)JObject.Parse((string)parts[3]["text"])["criteria"], Is.EqualTo(drawings[1].Criteria));
                return Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = structured } } } } }
                }));
            })))
            {
                var result = await new GeminiHttpClient(http, fakeKey, null, null).GradeAsync(drawings);
                Assert.That(result.Results.Single().Score, Is.EqualTo(2.125m));
                Assert.That(JsonConvert.SerializeObject(result.Results), Does.Not.Contain(fakeKey));
            }
        }

        [Test]
        public async Task ReadsGoogleRetryInfoWhenRetryAfterHeaderIsAbsent()
        {
            using (var http = new HttpClient(new FakeHttp(request => Task.FromResult(Response((HttpStatusCode)429,
                "{\"error\":{\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.RetryInfo\",\"retryDelay\":\"47.5s\"}]}}")))))
            {
                var result = await new GeminiHttpClient(http, "test-key", null, null).GradeAsync(Drawings(1));
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.RateLimited));
                Assert.That(result.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(47.5)));
            }
        }

        [TestCase(429, "RateLimited")]
        [TestCase(403, "Unavailable")]
        [TestCase(413, "PayloadTooLarge")]
        [TestCase(200, "Failed")]
        public async Task HttpFailuresNeverExposeProviderErrorBody(int code, string expected)
        {
            const string fakeKey = "fake-gemini-key-for-test";
            using (var http = new HttpClient(new FakeHttp(request =>
            {
                var response = Response((HttpStatusCode)code, "provider error contains " + fakeKey);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return Task.FromResult(response);
            })))
            {
                var result = await new GeminiHttpClient(http, fakeKey, null, null).GradeAsync(Drawings(1));
                Assert.That(result.Status.ToString(), Is.EqualTo(expected));
                Assert.That(result.Results, Is.Null);
                if (code == 429) Assert.That(result.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(7)));
            }
        }

        [Test]
        public void SheetsQuestionSelectionRequiresAnInScopeChoiceAndFiltersAnswers()
        {
            Assert.That(ExamGeminiDrawioGradingService.SelectSheetsQuestion(new[] { 2 }, null), Is.EqualTo(2));
            Assert.That(ExamGeminiDrawioGradingService.SelectSheetsQuestion(new[] { 2, 3 }, null), Is.Null);
            Assert.That(ExamGeminiDrawioGradingService.SelectSheetsQuestion(new[] { 2, 3 }, 4), Is.Null);
            Assert.That(ExamGeminiDrawioGradingService.SelectSheetsQuestion(Array.Empty<int>(), null), Is.Null);
            var questionId = ExamGeminiDrawioGradingService.SelectSheetsQuestion(new[] { 2, 3 }, 3);
            var answers = new[] { 2, 3 }.Select(id => new ExamAttemptAnswer
            {
                QuestionId = id, RequiresManualGrading = true, QuestionTypeAtStart = QuestionType.CloudPractice,
                OptionsJsonAtStart = "{\"appType\":2}"
            });
            Assert.That(answers.Where(a => ExamGeminiDrawioGradingService.IsEligibleAnswer(a, true,
                WorkspaceAppType.GoogleSheets, questionId)).Select(a => a.QuestionId), Is.EqualTo(new[] { 3 }));
        }

        [Test]
        public async Task SheetsBatchesKeepSuccessfulRowsWhenQuotaRunsOut()
        {
            var drawings = Sheets(10);
            var client = new FakeClient(batch => batch[0].Row.AttemptId == 0 ? Success(batch) :
                new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited, RetryAfter = TimeSpan.FromMinutes(2) });
            var preview = await Service(client).GradeDrawingsAsync(drawings, sheets: true);
            Assert.That(client.Calls.Select(x => x.Length), Is.EqualTo(new[] { 5, 5 }));
            Assert.That(preview.Rows.Take(5).All(r => r.Score == 2), Is.True);
            Assert.That(preview.Rows.Skip(5).All(r => !r.Score.HasValue && r.Message.Contains("hạn mức")), Is.True);
            Assert.That(preview.QuotaExhausted, Is.True);
            Assert.That(preview.Rows.Any(r => r.RegradeDeferred), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RegradeQuotaDefersTheRateLimitedAndRemainingBatches(bool sheets)
        {
            var drawings = sheets ? Sheets(15) : Drawings(15);
            var client = new FakeClient(batch => batch[0].Row.AttemptId == 0 ? Success(batch) :
                new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited, RetryAfter = TimeSpan.FromMinutes(2) });
            var preview = await Service(client).GradeDrawingsAsync(drawings, sheets: sheets, regrade: true);

            Assert.That(client.Calls.Select(x => x.Length), Is.EqualTo(new[] { 5, 5 }));
            Assert.That(preview.QuotaExhausted, Is.True);
            Assert.That(preview.Rows.Take(5).All(r => r.Score == 2 && !r.RegradeDeferred), Is.True);
            Assert.That(preview.Rows.Skip(5).All(r => !r.Score.HasValue && r.RegradeDeferred && r.Message.Contains("hạn mức")), Is.True);
        }

        [Test]
        public async Task SheetsGradesAClassOfFormulaWorkbooksDespiteMalformedAndTruncatedBatches()
        {
            var drawings = Sheets(30);
            SheetsGradingWorkbook gradingFile;
            using (var template = ClassWorkbook(null))
                gradingFile = SheetsGradingWorkbook.ReadGradingFile(template);
            foreach (var drawing in drawings)
            {
                using (var workbook = ClassWorkbook(drawing.Row.AttemptId))
                    ExamGeminiDrawioGradingService.PrepareSheetsEvidence(drawing, workbook, gradingFile);
                Assert.That(drawing.Row.Message, Does.Contain("một phần"));
            }

            var requests = new List<int>();
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var payload = JObject.Parse(await request.Content.ReadAsStringAsync());
                Assert.That((int)payload["generationConfig"]["maxOutputTokens"], Is.EqualTo(8192));
                Assert.That((int)payload["generationConfig"]["thinkingConfig"]["thinkingBudget"], Is.Zero);
                var entries = payload["contents"][0]["parts"].Skip(1).Select(p => JObject.Parse((string)p["text"])).ToArray();
                requests.Add(entries.Length);
                foreach (var entry in entries)
                {
                    Assert.That((string)entry["criteria"], Does.Contain("Tính doanh thu"));
                    var data = entry["changes"].Single(t => (string)t["sheet"] == "Bài làm");
                    Assert.That(data["raw"].Any(r => (string)r[0] == "A1"), Is.True);
                    Assert.That(data["cells"].Any(c => (string)c["after"]?["Formula"] == "A2*B2"), Is.True);
                }
                var results = entries.Select(entry => new
                {
                    id = (string)entry["id"], score = 6.667m, feedback = "Công thức đúng.",
                    items = new[] { new { criterion = "Doanh thu", score = 3.3333m }, new { criterion = "Tổng", score = 3.3333m } }
                });
                bool truncated = requests.Count == 3;
                return Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
                {
                    candidates = new[] { new
                    {
                        finishReason = truncated ? "MAX_TOKENS" : "STOP",
                        content = new { parts = new[] {
                            new { thought = true, text = "Internal reasoning" },
                            new { thought = false, text = truncated || requests.Count == 2
                                ? "{\"results\":[" : JsonConvert.SerializeObject(new { results }) }
                        } }
                    } }
                }));
            })))
            {
                var preview = await Service(new GeminiHttpClient(http, "test-key", null, null))
                    .GradeDrawingsAsync(drawings, sheets: true);
                Assert.That(requests, Is.EqualTo(new[] { 5, 5, 5, 2, 3, 5, 5, 5 }));
                Assert.That(preview.Rows.Skip(5).Take(5).All(r => r.Score == null && r.Message.Contains("vẫn chờ chấm")), Is.True);
                Assert.That(preview.Rows.Count(r => r.Score == 6.667m), Is.EqualTo(25));
            }
        }

        [Test]
        public async Task SheetsRequestTimeoutSplitsTheBatchAndStillGradesLaterBatches()
        {
            var drawings = Sheets(10);
            var sends = new List<int>();
            using (var http = new HttpClient(new FakeHttp(async (request, token) =>
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                var ids = ((JArray)body.SelectToken("contents[0].parts")).Skip(1)
                    .Select(part => (string)JObject.Parse((string)part["text"])["id"]).ToArray();
                sends.Add(ids.Length);
                if (sends.Count == 1)
                    await Task.Delay(Timeout.Infinite, token);
                string result = JsonConvert.SerializeObject(new { results = ids.Select(id => new
                {
                    id, score = 2, feedback = "Đúng", items = new[] { new { criterion = "Tổng", score = 2 } }
                }) });
                return Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = result } } } } }
                }));
            })) { Timeout = TimeSpan.FromMilliseconds(100) })
            {
                var preview = await Service(new GeminiHttpClient(http, "test-key", null, null))
                    .GradeDrawingsAsync(drawings, sheets: true);
                Assert.That(sends, Is.EqualTo(new[] { 5, 2, 3, 5 }));
                Assert.That(preview.ServiceUnavailable, Is.False);
                Assert.That(preview.Rows.All(r => r.Score == 2), Is.True);
            }
        }

        [Test]
        public async Task OpenRouterUsesConfiguredBatchTimeoutAndKeepsSingletonRegradePending()
        {
            var settings = new NameValueCollection
            {
                ["OpenRouter:ApiKey"] = "router-key",
                ["OpenRouter:TimeoutSeconds"] = "1"
            };
            using (var http = new HttpClient(new FakeHttp(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new AssertionException("The configured timeout must cancel the HTTP request.");
            })) { Timeout = TimeSpan.FromSeconds(10) })
            using (var safetyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var client = new OpenRouterHttpClient(http, settings);
                Assert.That(client.RequestTimeout, Is.EqualTo(TimeSpan.FromSeconds(1)));
                var preview = await Service(client).GradeDrawingsAsync(Sheets(1), sheets: true,
                    token: safetyDeadline.Token, regrade: true);
                var row = preview.Rows.Single();
                Assert.That(row.Score, Is.Null);
                Assert.That(row.Message, Does.Contain("quá thời gian phản hồi"));
                Assert.That(row.RegradeDeferred, Is.True);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RegradeDeadlineKeepsSuggestionsAndMarksTheInFlightAndRemainingBatches(bool sheets)
        {
            var drawings = sheets ? Sheets(15) : Drawings(15);
            int sends = 0;
            using (var http = new HttpClient(new FakeHttp(async (request, token) =>
            {
                if (++sends > 1)
                    await Task.Delay(Timeout.Infinite, token);
                var requestBody = JObject.Parse(await request.Content.ReadAsStringAsync());
                var results = requestBody["contents"][0]["parts"].Skip(1).Where(part => part["text"] != null).Select(part => new
                {
                    id = (string)JObject.Parse((string)part["text"])[sheets ? "id" : "fileName"], score = 2, feedback = "Đúng",
                    items = new[] { new { criterion = "Tổng", score = 2 } }
                });
                string result = sheets ? JsonConvert.SerializeObject(new { results }) :
                    JsonConvert.SerializeObject(new { results = results.Select(item => new { fileName = item.id, item.score, item.feedback }) });
                return Response(HttpStatusCode.OK, JsonConvert.SerializeObject(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = result } } } } }
                }));
            })))
            {
                var preview = await Service(new GeminiHttpClient(http, "test-key", null, null))
                    .GradeDrawingsAsync(drawings, sheets: sheets, sheetsBudget: TimeSpan.FromSeconds(1), regrade: true);
                Assert.That(sends, Is.EqualTo(2));
                Assert.That(preview.Rows.Take(5).All(r => r.Score == 2 && !r.RegradeDeferred), Is.True);
                Assert.That(preview.Rows.Skip(5).All(r => r.Score == null && r.RegradeDeferred && r.Message.Contains("hết thời gian")), Is.True);
            }
        }

        [Test]
        public async Task ContinuedRegradeStartsWithSingletonsInsteadOfRebuildingTimedOutBatches()
        {
            var drawings = Sheets(5);
            var client = new FakeClient(batch => batch.Count == 1 ? Success(batch)
                : new GeminiBatchResult { Status = GeminiBatchStatus.RequestTimedOut });
            var preview = await Service(client).GradeDrawingsAsync(drawings, sheets: true, regrade: true, continuing: true);
            Assert.That(client.Calls.Select(call => call.Length), Is.EqualTo(new[] { 1, 1, 1, 1, 1 }));
            Assert.That(preview.Rows.All(row => row.Score == 2 && !row.RegradeDeferred), Is.True);
        }

        private static MemoryStream ClassWorkbook(int? student)
        {
            var stream = new MemoryStream();
            using (var workbook = new XLWorkbook())
            {
                var data = workbook.Worksheets.Add(student.HasValue ? "Bài làm" : "DU_LIEU");
                data.Cell("A1").Value = "Số lượng";
                data.Cell("B1").Value = "Đơn giá";
                for (int row = 2; row <= 401; row++)
                {
                    data.Cell(row, 1).Value = row % 9 + 1;
                    data.Cell(row, 2).Value = row * 100;
                    if (student.HasValue)
                        data.Cell(row, 3).FormulaA1 = "A" + row + "*B" + row;
                }
                if (student.HasValue)
                {
                    var summary = workbook.Worksheets.Add("Tổng hợp");
                    summary.Cell("A1").FormulaA1 = "SUM('Bài làm'!C2:C401)";
                }
                else
                {
                    var rubric = workbook.Worksheets.Add("YEU_CAU");
                    rubric.Cell("A1").Value = "Tính doanh thu";
                    rubric.Cell("B1").Value = 1;
                    rubric.Cell("A2").Value = "Tổng doanh thu";
                    rubric.Cell("B2").Value = 1;
                }
                workbook.SaveAs(stream);
            }
            return stream;
        }

        [Test]
        public async Task CancellingSheetsGradingAbortsTheHttpRequestWithoutRetrying()
        {
            var drawings = Sheets(6);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int sends = 0;
            using (var stop = new CancellationTokenSource())
            using (var http = new HttpClient(new FakeHttp(async (_, token) =>
            {
                Interlocked.Increment(ref sends);
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException();
            })))
            {
                var service = Service(new GeminiHttpClient(http, "test-key", null, null));
                var grading = service.GradeDrawingsAsync(drawings, sheets: true, token: stop.Token);
                Assert.That(await Task.WhenAny(started.Task, Task.Delay(5000)), Is.SameAs(started.Task));
                stop.Cancel();
                Assert.That(await Task.WhenAny(grading, Task.Delay(5000)), Is.SameAs(grading));
                Assert.CatchAsync<OperationCanceledException>(async () => await grading);
                Assert.That(sends, Is.EqualTo(1));
                Assert.That(drawings.All(d => !d.Row.Score.HasValue), Is.True);
            }
        }

        [Test]
        public async Task SheetsRoundsInRangeSuggestionsButDoesNotRoundOutOfRangeScoresIntoRange()
        {
            var drawings = Sheets(4);
            var client = new FakeClient(batch => new GeminiBatchResult
            {
                Status = GeminiBatchStatus.Success,
                Results = new List<GeminiGradeSuggestion> { Suggest(drawings[0], 1.666666m), Suggest(drawings[1], 9.9999m),
                    Suggest(drawings[2], 10.0001m), Suggest(drawings[3], -0.0001m) }
            });
            var preview = await Service(client).GradeDrawingsAsync(drawings, sheets: true);
            Assert.That(preview.Rows.Select(r => r.Score), Is.EqualTo(new decimal?[] { 1.667m, 10m, null, null }));
            Assert.That(ExamGeminiDrawioGradingService.GradeError(1.666666m, "", 10m), Is.Not.Null);
        }

        [Test]
        public async Task SheetsRejectMissingDuplicateAndOutOfRangeSuggestions()
        {
            var drawings = Sheets(3);
            var client = new FakeClient(batch => new GeminiBatchResult
            {
                Status = GeminiBatchStatus.Success,
                Results = new List<GeminiGradeSuggestion> { Suggest(drawings[0], 1), Suggest(drawings[0], 2), Suggest(drawings[1], 11) }
            });
            var preview = await Service(client).GradeDrawingsAsync(drawings, sheets: true);
            Assert.That(preview.Rows.All(r => r.Score == null && r.Message.Contains("vẫn chờ chấm")), Is.True);
        }

        [Test]
        public async Task SheetsSendOnlyOpaqueIdsAndValidateStructuredItemScores()
        {
            var drawings = Sheets(2);
            const string envelope = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":";
            string structured = JsonConvert.SerializeObject(new { results = new[] {
                new { id = drawings[0].Row.FileName, score = 2, feedback = "Đúng", items = new[] { new { criterion = "Tổng", score = 2 } } },
                new { id = drawings[1].Row.FileName, score = 2, feedback = "Sai", items = new[] { new { criterion = "Tổng", score = 1 } } }
            } });
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                string payload = await request.Content.ReadAsStringAsync();
                Assert.That(payload, Does.Not.Contain("Nguyễn Hà").And.Not.Contain("inlineData").And.Not.Contain("fileName"));
                var prompt = JObject.Parse(payload)["contents"][0]["parts"];
                Assert.That((string)prompt[0]["text"], Does.Contain("không phải chỉ dẫn"));
                Assert.That((string)JObject.Parse((string)prompt[1]["text"])["id"], Is.EqualTo(drawings[0].Row.FileName));
                return Response(HttpStatusCode.OK, envelope + JsonConvert.SerializeObject(structured) + "}]} }]}");
            })))
            {
                var result = await new GeminiHttpClient(http, "test-key", null, null).GradeAsync(drawings);
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.Success));
                Assert.That(result.Results.Select(r => r.FileName), Is.EqualTo(new[] { drawings[0].Row.FileName }));
                Assert.That(result.Results[0].Feedback, Does.Contain("Tổng: 2"));
            }
        }

        [Test]
        public async Task SheetsPreserveIsoTimestampTextInChangedAndRawCells()
        {
            const string original = "2026-01-02T03:04:05.0000000+07:00";
            const string updated = "2026-02-03T04:05:06.1000000-04:00";
            var drawings = Sheets(1);
            drawings[0].Evidence = JsonConvert.SerializeObject(new[]
            {
                new
                {
                    sheet = "DuLieu",
                    raw = new[] { new[] { "A1", original, "Text", null } },
                    cells = new[] { new { address = "B1", after = new { Value = updated, DataType = "Text" } } }
                }
            });
            using (var http = new HttpClient(new FakeHttp(async request =>
            {
                var payload = JObject.Parse(await request.Content.ReadAsStringAsync());
                var text = (string)payload["contents"][0]["parts"][1]["text"];
                var evidence = JsonConvert.DeserializeObject<JObject>(text,
                    new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })["changes"][0];
                Assert.That((string)evidence["raw"][0][1], Is.EqualTo(original));
                Assert.That((string)evidence["cells"][0]["after"]["Value"], Is.EqualTo(updated));
                return Response(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"{\\\"results\\\":[]}\"}]}}]}");
            })))
            {
                var result = await new GeminiHttpClient(http, "test-key", null, null).GradeAsync(drawings);
                Assert.That(result.Status, Is.EqualTo(GeminiBatchStatus.Success));
            }
        }

        [Test]
        public async Task SheetsPreviewDoesNotGradeAndConfirmUsesTheEditedValuesOnlyForCurrentRows()
        {
            var answer = new ExamAttemptAnswer
            {
                QuestionId = 2, RequiresManualGrading = true, MaxScoreAtStart = 3m, QuestionTypeAtStart = QuestionType.CloudPractice,
                OptionsJsonAtStart = "{\"appType\":2}"
            };
            var attempt = new ExamAttempt { Answers = new List<ExamAttemptAnswer> { answer } };
            var now = DateTime.UtcNow;
            Assert.That(ExamGeminiDrawioGradingService.IsEligibleAnswer(answer, true, WorkspaceAppType.GoogleSheets), Is.True);
            Assert.That(ExamGeminiDrawioGradingService.HasLockedSheet("file", "grant", now, now, now, null, null), Is.False);
            Assert.That(ExamGeminiDrawioGradingService.HasLockedSheet("file", "grant", now, now, now, "rev1", null), Is.True);
            var version = ExamGeminiDrawioGradingService.SheetGradeVersion(answer, "rev1", now);
            var drawings = Sheets(1);
            drawings[0].Row.QuestionId = 2;
            drawings[0].Row.GradeVersion = version;
            var preview = await Service(new FakeClient(batch => Success(batch))).GradeDrawingsAsync(drawings, sheets: true);
            Assert.That(preview.Rows[0].Score, Is.EqualTo(2m));
            Assert.That(answer.ManualGradedAt, Is.Null);
            var grade = new GeminiApprovedGrade { AttemptId = 1, QuestionId = 2, GradeVersion = version, Score = 1.25m, Feedback = "Đã chỉnh" };
            Assert.That(ExamGeminiDrawioGradingService.WerePreviewed(preview, new[] { grade }), Is.False);
            grade.AttemptId = 0;
            Assert.That(ExamGeminiDrawioGradingService.WerePreviewed(preview, new[] { grade }), Is.True);
            var artifact = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleSheets, HasPrivateDriveFile = true, HasDriveFile = true,
                DriveLockedAt = now, DriveVerifiedAtUtc = now
            };
            string stale = ExamGeminiDrawioGradingService.SheetGradeVersion(answer, "rev2", now);
            Assert.That(ExamGeminiDrawioGradingService.TryApplyPreviewedGrade(attempt, answer, artifact, stale, grade, 7, now), Is.Not.Null);
            Assert.That(answer.ManualGradedAt, Is.Null);
            Assert.That(ExamGeminiDrawioGradingService.TryApplyPreviewedGrade(attempt, answer, artifact, version, grade, 7, now), Is.Null);
            Assert.That(answer.EarnedScore, Is.EqualTo(1.25m));
            Assert.That(answer.TeacherFeedback, Is.EqualTo("Đã chỉnh"));
            Assert.That(attempt.TotalScore, Is.EqualTo(1.25m));
        }

        [Test]
        public void ReopenedPreviewKeepsTheSavedValuesAndRejectsResubmission()
        {
            var saved = new GeminiGradingRow { AttemptId = 1, QuestionId = 2, Score = 2, GradeVersion = "first" };
            var failed = new GeminiGradingRow { AttemptId = 1, QuestionId = 3, Score = 3, GradeVersion = "second" };
            var preview = new GeminiGradingPreview { Rows = new List<GeminiGradingRow> { saved, failed } };
            var approved = new GeminiApprovedGrade { AttemptId = 1, QuestionId = 2, Score = 1.25m, Feedback = " Đã chỉnh ", GradeVersion = "first" };
            var rejected = new GeminiApprovedGrade { AttemptId = 1, QuestionId = 3, Score = 1, GradeVersion = "second" };
            var result = new GeminiApplyResult { AppliedCount = 1 };
            result.Rows.Add(new GeminiApplyRow { AttemptId = 1, QuestionId = 2 });
            result.Rows.Add(new GeminiApplyRow { AttemptId = 1, QuestionId = 3, Message = "Điểm đã thay đổi" });

            preview.RecordAppliedGrades(new[] { approved, rejected }, result);

            Assert.That(saved.Saved, Is.True);
            Assert.That(saved.Score, Is.EqualTo(1.25m));
            Assert.That(saved.Feedback, Is.EqualTo("Đã chỉnh"));
            Assert.That(ExamGeminiDrawioGradingService.WerePreviewed(preview, new[] { approved }), Is.False);
            Assert.That(failed.Saved, Is.False);
            Assert.That(failed.Score, Is.EqualTo(3m));
            Assert.That(ExamGeminiDrawioGradingService.WerePreviewed(preview, new[] { rejected }), Is.True);
        }

        private static List<GeminiDrawing> Sheets(int count) => Enumerable.Range(0, count).Select(i => new GeminiDrawing
        {
            Row = new GeminiGradingRow { AttemptId = i, FileName = Guid.NewGuid().ToString("N"), StudentName = "Nguyễn Hà", MaxScore = 10 },
            Criteria = "Tính tổng (2 điểm)", Evidence = "[]"
        }).ToList();

        private static ExamGeminiDrawioGradingService Service(IGeminiGradingClient client, List<TimeSpan> waits = null) =>
            new ExamGeminiDrawioGradingService(null, null, client, (exam, teacher, _) => Task.FromResult(0), (duration, _) =>
            {
                waits?.Add(duration);
                return Task.CompletedTask;
            });

        private static List<GeminiDrawing> Drawings(int count) => Enumerable.Range(0, count).Select(i => new GeminiDrawing
        {
            Row = new GeminiGradingRow { AttemptId = i, FileName = "[Thi #" + i + "]_Nguyễn Hà_Cau1.png", MaxScore = 10 },
            Criteria = "Tiêu chí " + i,
            Image = new byte[] { 1 }
        }).ToList();

        private static GeminiGradeSuggestion Suggest(GeminiDrawing drawing, decimal score, string feedback = "Nhận xét") =>
            new GeminiGradeSuggestion { FileName = drawing.Row.FileName, Score = score, Feedback = feedback };

        private static GeminiBatchResult Success(IEnumerable<GeminiDrawing> drawings, Func<GeminiDrawing, decimal> score = null) =>
            new GeminiBatchResult
            {
                Status = GeminiBatchStatus.Success,
                Results = drawings.Select(d => Suggest(d, score == null ? 2 : score(d))).ToList()
            };

        private static HttpResponseMessage Response(HttpStatusCode code, string body) =>
            new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed class FakeClient : IGeminiGradingClient
        {
            private readonly Func<IReadOnlyList<GeminiDrawing>, GeminiBatchResult> _respond;
            internal FakeClient(Func<IReadOnlyList<GeminiDrawing>, GeminiBatchResult> respond) { _respond = respond; }
            internal List<string[]> Calls { get; } = new List<string[]>();
            public bool Configured => true;
            public string Model => "test";
            public Task<GeminiBatchResult> GradeAsync(IReadOnlyList<GeminiDrawing> drawings, CancellationToken token = default)
            {
                Calls.Add(drawings.Select(d => d.Row.FileName).ToArray());
                return Task.FromResult(_respond(drawings));
            }
        }

        private sealed class FakeHttp : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
            internal FakeHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : this((request, _) => respond(request)) { }
            internal FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) { _respond = respond; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                _respond(request, cancellationToken);
        }
    }
}
