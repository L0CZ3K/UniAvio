using System;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Model modyfikacji zajęć (odwołanie, zmiana sali, przeniesienie terminu, zadanie, egzamin).
    /// </summary>
    public class LessonModification
    {
        public string LessonKey { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public DateTime OriginalStart { get; set; }
        public bool IsCanceled { get; set; }
        public string? CancelReason { get; set; }
        public DateTime? ModifiedStart { get; set; }
        public DateTime? ModifiedEnd { get; set; }
        public string? ModifiedPlace { get; set; }
        public bool HasExam { get; set; }
        public string? ExamDetails { get; set; }
        public bool? IsExamGlobal { get; set; }
        public string? ExamAuthorId { get; set; }

        public bool HasTask { get; set; }
        public string? TaskDetails { get; set; }
        public bool? IsTaskGlobal { get; set; }
        public string? TaskAuthorId { get; set; }

        public bool IsGroupModification { get; set; }
        public string? GroupCode { get; set; }

        public bool GetEffectiveIsExamGlobal()
            => IsExamGlobal ?? (IsGroupModification || !string.IsNullOrEmpty(GroupCode));

        public bool GetEffectiveIsTaskGlobal()
            => IsTaskGlobal ?? (IsGroupModification || !string.IsNullOrEmpty(GroupCode));

        /// <summary>
        /// Zwraca treść kolokwium (z bezpiecznym odczytem starszych rekordów JSON, gdzie opis kolokwium był zapisany w TaskDetails).
        /// </summary>
        public string GetEffectiveExamDetails()
        {
            if (!string.IsNullOrEmpty(ExamDetails))
                return ExamDetails;

            return HasExam && !HasTask ? (TaskDetails ?? string.Empty) : string.Empty;
        }

        public static bool CanPublishGlobalTaskOrExam(bool hasManagementPrivileges, string? groupCode)
            => hasManagementPrivileges && !string.IsNullOrWhiteSpace(groupCode);

        public static bool CanDeleteTaskOrExam(bool isGlobalEntry, bool hasManagementPrivileges)
            => !isGlobalEntry || hasManagementPrivileges;

        public bool HasActiveModifications()
            => IsCanceled
            || ModifiedStart.HasValue
            || ModifiedEnd.HasValue
            || !string.IsNullOrWhiteSpace(ModifiedPlace)
            || HasExam
            || HasTask;

        public bool HasNonTaskModifications()
            => IsCanceled
            || ModifiedStart.HasValue
            || ModifiedEnd.HasValue
            || !string.IsNullOrWhiteSpace(ModifiedPlace);

        /// <summary>
        /// Czyści wybrany wpis (kolokwium, zadanie lub oba) bez naruszania drugiego wpisu, odwołania, zmiany sali ani przesuniętego terminu.
        /// </summary>
        public void ClearTaskOrExam(bool? clearExamOnly = null)
        {
            if (clearExamOnly != false)
            {
                HasExam = false;
                ExamDetails = null;
                IsExamGlobal = null;
                ExamAuthorId = null;
            }

            if (clearExamOnly != true)
            {
                HasTask = false;
                TaskDetails = null;
                IsTaskGlobal = null;
                TaskAuthorId = null;
            }
        }
    }
}
