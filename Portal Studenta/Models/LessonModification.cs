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
        public bool HasTask { get; set; }
        public string? TaskDetails { get; set; }
        public bool? IsTaskOrExamGlobal { get; set; }
        public string? TaskAuthorId { get; set; }
        public bool IsGroupModification { get; set; }
        public string? GroupCode { get; set; }

        /// <summary>
        /// Określa, czy wpis kolokwium/zadania ma charakter grupowy (Starosta/Admin),
        /// z kompatybilnością wsteczną dla starszych rekordów bez ustawionej flagi.
        /// </summary>
        public bool GetEffectiveIsTaskOrExamGlobal()
        {
            if (IsTaskOrExamGlobal.HasValue)
            {
                return IsTaskOrExamGlobal.Value;
            }

            return IsGroupModification || !string.IsNullOrEmpty(GroupCode);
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
        /// Czyści flagi kolokwium/zadania bez naruszania odwołania, zmiany sali ani przesuniętego terminu.
        /// </summary>
        public void ClearTaskOrExam(bool? clearExamOnly = null)
        {
            if (clearExamOnly == true)
            {
                HasExam = false;
            }
            else if (clearExamOnly == false)
            {
                HasTask = false;
            }
            else
            {
                HasExam = false;
                HasTask = false;
            }

            if (!HasExam && !HasTask)
            {
                TaskDetails = null;
                IsTaskOrExamGlobal = null;
                TaskAuthorId = null;
            }
        }
    }
}
