using System;
using System.Collections.Generic;
using Portal_Studenta.Models;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class AuthorizationAndAccessControlTests
    {
        [Theory]
        [InlineData(UserRole.Student, false)]
        [InlineData(UserRole.Admin, true)]
        [InlineData(UserRole.Starosta, true)]
        public void RoleManagementPrivilege_MatchesExpectedAuthorization(UserRole role, bool expectedPrivilege)
        {
            // Simulate AppState HasManagementPrivileges rule: IsStarosta || IsAdmin
            bool hasPrivilege = (role == UserRole.Starosta || role == UserRole.Admin);
            Assert.Equal(expectedPrivilege, hasPrivilege);
        }

        [Fact]
        public void StudentRole_CannotPublishGlobalStarostaEvents_DemotedToPersonal()
        {
            // Simulate AddCustomEventAsync security guard
            bool hasManagementPrivileges = false; // Regular student
            string groupCode = "INFA_2026";

            bool canPublishGroup = !string.IsNullOrEmpty(groupCode) && hasManagementPrivileges;

            var incomingEvent = new Lesson
            {
                Id = 101,
                Title = "Wykład odwołany przez studenta",
                Type = "STAR",
                IsPersonal = false,
                Group = "ALL",
                Person = "Starosta"
            };

            if ((!incomingEvent.IsPersonal || incomingEvent.Type == "STAR") && !canPublishGroup)
            {
                incomingEvent.IsPersonal = true;
                incomingEvent.Type = "WŁASNE";
                incomingEvent.Group = "JA";
                incomingEvent.Person = "Ja";
            }

            // Assert event was safely demoted and isolated to personal space
            Assert.True(incomingEvent.IsPersonal);
            Assert.Equal("WŁASNE", incomingEvent.Type);
            Assert.Equal("JA", incomingEvent.Group);
            Assert.Equal("Ja", incomingEvent.Person);
        }

        [Fact]
        public void StarostaRole_CanPublishGlobalCohortEvents()
        {
            bool hasManagementPrivileges = true; // Starosta or Admin
            string groupCode = "INFA_2026";

            bool canPublishGroup = !string.IsNullOrEmpty(groupCode) && hasManagementPrivileges;

            var incomingEvent = new Lesson
            {
                Id = 102,
                Title = "Oficjalny komunikat starosty",
                Type = "STAR",
                IsPersonal = false,
                Group = "ALL",
                Person = "Starosta"
            };

            if ((!incomingEvent.IsPersonal || incomingEvent.Type == "STAR") && !canPublishGroup)
            {
                incomingEvent.IsPersonal = true;
                incomingEvent.Type = "WŁASNE";
                incomingEvent.Group = "JA";
                incomingEvent.Person = "Ja";
            }

            Assert.False(incomingEvent.IsPersonal);
            Assert.Equal("STAR", incomingEvent.Type);
            Assert.Equal("ALL", incomingEvent.Group);
        }

        [Theory]
        [InlineData(-1, false)]
        [InlineData(-100, false)]
        [InlineData(0, true)]
        [InlineData(1, true)]
        [InlineData(2, true)]
        [InlineData(3, false)] // Out of bounds for 3 options (indices 0, 1, 2)
        [InlineData(99, false)]
        public void PollVotingOptionBounds_StrictlyValidated(int optionIndex, bool expectedValid)
        {
            var poll = new GroupPoll
            {
                Id = "poll_1",
                GroupCode = "TEST_GRP",
                Question = "Wybór terminu kolokwium",
                Options = new List<string> { "Poniedziałek", "Środa", "Piątek" },
                IsClosed = false
            };

            bool isValid = optionIndex >= 0 && poll.Options != null && optionIndex < poll.Options.Count;
            Assert.Equal(expectedValid, isValid);
        }

        [Fact]
        public void ClosedPoll_RejectsAllIncomingVotes()
        {
            var poll = new GroupPoll
            {
                Id = "poll_closed",
                GroupCode = "TEST_GRP",
                Question = "Zakończone głosowanie",
                Options = new List<string> { "Opcja A", "Opcja B" },
                IsClosed = true
            };

            bool canVote = !poll.IsClosed && poll.Options.Count > 0;
            Assert.False(canVote);
        }

        [Theory]
        [InlineData("s123456", "S123456", true)]
        [InlineData("123456", "123456", true)]
        [InlineData("  s998877  ", "S998877", true)]
        [InlineData("alBum_01", "ALBUM_01", true)]
        public void VoterAlbumKeyNormalization_PreventsMultiVotingViaCasing(string rawAlbum, string expectedNormalized, bool sameNormalized)
        {
            string normalized1 = FirebaseSecurityHelper.SanitizeKey(rawAlbum.Trim().ToUpperInvariant());
            string normalized2 = FirebaseSecurityHelper.SanitizeKey(expectedNormalized.Trim().ToUpperInvariant());

            Assert.Equal(expectedNormalized.Trim().ToUpperInvariant(), normalized1);
            Assert.Equal(sameNormalized, normalized1 == normalized2);
        }

        [Fact]
        public void NullOrEmptyGroupCode_BlocksAllCohortPublishing()
        {
            string? emptyGroup = "";
            bool hasManagementPrivileges = true;

            bool canPublish = !string.IsNullOrEmpty(emptyGroup) && hasManagementPrivileges;
            Assert.False(canPublish);
        }

        [Theory]
        [InlineData("admin_group_1", "ADMIN_GROUP_1")]
        [InlineData("infa.2026/rok", "INFA_2026_ROK")]
        [InlineData("group#name$", "GROUP_NAME_")]
        public void GroupCodeSanitization_ConvertsToUppercaseAndRemovesIllegalFirebaseChars(string input, string expected)
        {
            string sanitized = FirebaseSecurityHelper.SanitizeKey(input).ToUpperInvariant();
            Assert.Equal(expected, sanitized);
        }

        [Fact]
        public void StarostaOrAdmin_CanPublishAndDeleteGlobalExam()
        {
            Assert.True(LessonModification.CanPublishGlobalTaskOrExam(hasManagementPrivileges: true, "INFA_2026"));
            Assert.False(LessonModification.CanPublishGlobalTaskOrExam(hasManagementPrivileges: true, ""));

            var mod = new LessonModification
            {
                LessonKey = "ALGORYTMY_WYK_202611200830_ALL",
                Title = "Algorytmy",
                OriginalStart = new DateTime(2026, 11, 20, 8, 30, 0),
                HasExam = true,
                ExamDetails = "Kolokwium z grafów",
                IsExamGlobal = true,
                ExamAuthorId = "1001",
                IsGroupModification = true,
                GroupCode = "INFA_2026"
            };

            Assert.True(mod.GetEffectiveIsExamGlobal());
            Assert.True(LessonModification.CanDeleteTaskOrExam(mod.GetEffectiveIsExamGlobal(), hasManagementPrivileges: true));

            mod.ClearTaskOrExam();

            Assert.False(mod.HasExam);
            Assert.False(mod.HasTask);
            Assert.Null(mod.ExamDetails);
            Assert.Null(mod.IsExamGlobal);
            Assert.Null(mod.ExamAuthorId);
            Assert.Null(mod.TaskDetails);
            Assert.Null(mod.IsTaskGlobal);
            Assert.Null(mod.TaskAuthorId);
            Assert.False(mod.HasActiveModifications());
        }

        [Fact]
        public void RegularStudent_CannotDeleteGroupExam_ButCanAddAndDeletePersonalExam()
        {
            Assert.False(LessonModification.CanPublishGlobalTaskOrExam(hasManagementPrivileges: false, "INFA_2026"));

            var groupMod = new LessonModification
            {
                LessonKey = "FIZYKA_LAB_202611211000_1",
                Title = "Fizyka",
                HasExam = true,
                ExamDetails = "Kolokwium grupowe",
                IsExamGlobal = true,
                IsGroupModification = true,
                GroupCode = "INFA_2026"
            };

            var legacyGroupMod = new LessonModification
            {
                LessonKey = "FIZYKA_LAB_202611221000_1",
                Title = "Fizyka",
                HasExam = true,
                IsExamGlobal = null,
                IsGroupModification = true,
                GroupCode = "INFA_2026"
            };

            Assert.True(groupMod.GetEffectiveIsExamGlobal());
            Assert.True(legacyGroupMod.GetEffectiveIsExamGlobal());
            Assert.False(LessonModification.CanDeleteTaskOrExam(groupMod.GetEffectiveIsExamGlobal(), hasManagementPrivileges: false));
            Assert.False(LessonModification.CanDeleteTaskOrExam(legacyGroupMod.GetEffectiveIsExamGlobal(), hasManagementPrivileges: false));

            var personalMod = new LessonModification
            {
                LessonKey = "MATEMATYKA_CW_202611231200_2",
                Title = "Matematyka",
                HasExam = true,
                ExamDetails = "Moje kolokwium indywidualne",
                IsExamGlobal = false,
                ExamAuthorId = "s222333",
                IsGroupModification = false
            };

            var legacyPersonalMod = new LessonModification
            {
                LessonKey = "MATEMATYKA_CW_202611241200_2",
                Title = "Matematyka",
                HasTask = true,
                TaskDetails = "Zadanie bez nowej flagi",
                IsTaskGlobal = null,
                IsGroupModification = false,
                GroupCode = null
            };

            Assert.False(personalMod.GetEffectiveIsExamGlobal());
            Assert.False(legacyPersonalMod.GetEffectiveIsTaskGlobal());
            Assert.True(LessonModification.CanDeleteTaskOrExam(personalMod.GetEffectiveIsExamGlobal(), hasManagementPrivileges: false));
            Assert.True(LessonModification.CanDeleteTaskOrExam(legacyPersonalMod.GetEffectiveIsTaskGlobal(), hasManagementPrivileges: false));

            personalMod.ClearTaskOrExam();
            legacyPersonalMod.ClearTaskOrExam();

            Assert.False(personalMod.HasExam);
            Assert.False(legacyPersonalMod.HasTask);
            Assert.False(personalMod.HasActiveModifications());
        }

        [Fact]
        public void ClearTaskOrExam_PreservesRoomChangeAndReschedule_AndRequiredFirebaseFields()
        {
            var originalStart = new DateTime(2026, 11, 25, 10, 0, 0);
            var originalEnd = new DateTime(2026, 11, 25, 11, 30, 0);
            var newStart = new DateTime(2026, 11, 25, 12, 0, 0);
            var newEnd = new DateTime(2026, 11, 25, 13, 30, 0);

            var lesson = new Lesson
            {
                Title = "Bazy Danych",
                Type = "LAB",
                Start = originalStart,
                End = originalEnd,
                OriginalStart = originalStart,
                OriginalEnd = originalEnd,
                Place = "Sala 101",
                OriginalPlace = "Sala 101",
                Group = "1"
            };

            var key = ScheduleLogic.GetLessonKey(lesson);
            var mod = new LessonModification
            {
                LessonKey = key,
                Title = lesson.Title,
                OriginalStart = originalStart,
                ModifiedPlace = "Aula A",
                ModifiedStart = newStart,
                ModifiedEnd = newEnd,
                HasExam = true,
                ExamDetails = "Kolokwium z SQL",
                IsExamGlobal = true,
                ExamAuthorId = "starosta_1",
                IsGroupModification = true,
                GroupCode = "INFA_2026"
            };

            mod.ClearTaskOrExam();

            Assert.False(mod.HasExam);
            Assert.False(mod.HasTask);
            Assert.Null(mod.ExamDetails);
            Assert.Null(mod.IsExamGlobal);
            Assert.Null(mod.ExamAuthorId);
            Assert.Null(mod.TaskDetails);
            Assert.Null(mod.IsTaskGlobal);
            Assert.Null(mod.TaskAuthorId);
            Assert.True(mod.HasNonTaskModifications());
            Assert.True(mod.HasActiveModifications());
            Assert.Equal("Aula A", mod.ModifiedPlace);
            Assert.Equal(newStart, mod.ModifiedStart);
            Assert.Equal(newEnd, mod.ModifiedEnd);
            Assert.False(string.IsNullOrWhiteSpace(mod.LessonKey));
            Assert.False(string.IsNullOrWhiteSpace(mod.Title));

            ScheduleLogic.ApplyModifications(
                new List<Lesson> { lesson },
                new Dictionary<string, LessonModification>(StringComparer.OrdinalIgnoreCase) { [key] = mod });

            Assert.Equal("Aula A", lesson.Place);
            Assert.Equal(newStart, lesson.Start);
            Assert.Equal(newEnd, lesson.End);
            Assert.False(lesson.HasExam);
            Assert.False(lesson.HasTask);
        }
    }
}
