using Portal_Studenta.Models;

namespace Portal_Studenta.Services
{
    public partial class NoteService
    {
        // =======================================================
        // INTELIGENTNA HIERARCHIA FOLDERÓW Z USOS
        // =======================================================

        /// <summary>
        /// Builds hierarchical folder tree combining default system folders (All, Pinned, Shared, Uncategorized, Trash)
        /// with academic subjects and groups retrieved from USOS timetable.
        /// </summary>
        public List<NoteFolderNode> BuildFolderHierarchy(IEnumerable<Lesson>? scheduleLessons, string? language = null)
        {
            bool isEn = !string.IsNullOrEmpty(language) && language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var rootFolders = new List<NoteFolderNode>();

            List<Note> allNotesRaw;
            lock (_notes)
            {
                allNotesRaw = _notes.ToList();
            }

            var allNotesSnapshot = allNotesRaw.Where(n => !n.IsDeleted).ToList();
            var trashedCount = allNotesRaw.Count(n => n.IsDeleted);

            // 1. Domyślne foldery systemowe
            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_all",
                Name = isEn ? "All notes" : "Wszystkie notatki",
                Icon = "📝",
                FolderType = NoteFolderType.All,
                NoteCount = allNotesSnapshot.Count
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_pinned",
                Name = isEn ? "Pinned" : "Przypięte",
                Icon = "📌",
                FolderType = NoteFolderType.Pinned,
                NoteCount = allNotesSnapshot.Count(n => n.IsPinned)
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_devices",
                Name = isEn ? "My devices" : "Moje urządzenia",
                Icon = "📱💻",
                FolderType = NoteFolderType.BetweenDevices,
                NoteCount = allNotesSnapshot.Count(n => n.SharingMode == NoteSharingMode.BetweenDevices)
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_local",
                Name = isEn ? "Local only" : "Tylko lokalnie",
                Icon = "🔒",
                FolderType = NoteFolderType.LocalOnly,
                NoteCount = allNotesSnapshot.Count(n => n.SharingMode == NoteSharingMode.LocalOnly)
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_shared",
                Name = isEn ? "Shared with group" : "Udostępnione w grupie",
                Icon = "👥",
                FolderType = NoteFolderType.Shared,
                NoteCount = allNotesSnapshot.Count(n => n.SharingMode == NoteSharingMode.SharedWithAll || n.IsSharedWithGroup)
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_uncategorized",
                Name = isEn ? "Personal / Loose notes" : "Własne / Luźne notatki",
                Icon = "📁",
                FolderType = NoteFolderType.Uncategorized,
                NoteCount = allNotesSnapshot.Count(n => string.IsNullOrWhiteSpace(n.Subject))
            });

            rootFolders.Add(new NoteFolderNode
            {
                Id = "system_trash",
                Name = isEn ? "Trash (7 days)" : "Kosz (7 dni)",
                Icon = "🗑️",
                FolderType = NoteFolderType.Trash,
                NoteCount = trashedCount
            });

            // 2. Przedmioty z USOS oraz z istniejących notatek
            var lessons = scheduleLessons?.ToList() ?? new List<Lesson>();

            // Pobierz unikalne nazwy przedmiotów (z planu oraz z notatek)
            var subjectNames = lessons.Select(l => l.Title)
                .Concat(allNotesSnapshot.Select(n => n.Subject))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s)
                .ToList();

            foreach (var subject in subjectNames)
            {
                var subjectNode = new NoteFolderNode
                {
                    Id = $"subj_{subject}",
                    Name = subject,
                    Icon = "📚",
                    Subject = subject,
                    FolderType = NoteFolderType.Subject,
                    IsExpanded = true
                };

                // Wszystkie lekcje i notatki dla tego przedmiotu
                var subjectLessons = lessons.Where(l => string.Equals(l.Title, subject, StringComparison.OrdinalIgnoreCase)).ToList();
                var subjectNotes = allNotesSnapshot.Where(n => string.Equals(n.Subject, subject, StringComparison.OrdinalIgnoreCase)).ToList();

                subjectNode.NoteCount = subjectNotes.Count;

                // Pobierz typy zajęć dla tego przedmiotu (np. WYK, LAB, CW, PROJ)
                var types = subjectLessons.Select(l => NormalizeLessonType(l.Type))
                    .Concat(subjectNotes.Select(n => NormalizeLessonType(n.LessonType)))
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(t => t)
                    .ToList();

                foreach (var lessonType in types)
                {
                    var typeLessons = subjectLessons.Where(l => string.Equals(NormalizeLessonType(l.Type), lessonType, StringComparison.OrdinalIgnoreCase)).ToList();
                    var typeNotes = subjectNotes.Where(n => string.Equals(NormalizeLessonType(n.LessonType), lessonType, StringComparison.OrdinalIgnoreCase)).ToList();

                    var typeNode = new NoteFolderNode
                    {
                        Id = $"type_{subject}_{lessonType}",
                        Name = FormatLessonTypeName(lessonType, isEn),
                        Icon = GetLessonTypeIcon(lessonType),
                        Subject = subject,
                        LessonType = lessonType,
                        FolderType = NoteFolderType.LessonType,
                        NoteCount = typeNotes.Count,
                        IsExpanded = true
                    };

                    // Sprawdzamy podział na grupy:
                    // Szukamy unikalnych grup (np. "Gr. 1", "Gr. 2")
                    var distinctGroups = typeLessons.Select(l => CleanGroupName(l.Group))
                        .Concat(typeNotes.Select(n => CleanGroupName(n.GroupName)))
                        .Where(g => !string.IsNullOrWhiteSpace(g) && !string.Equals(g, "ALL", StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(g => g)
                        .ToList();

                    // Kluczowa zasada: jeśli jest WIĘCEJ NIŻ 1 grupa, tworzymy podfoldery grup.
                    // Jeśli jest tylko jedna grupa lub brak grup -> NIE tworzymy podfolderu grupy!
                    if (distinctGroups.Count > 1)
                    {
                        foreach (var group in distinctGroups)
                        {
                            var groupNotes = typeNotes.Where(n => string.Equals(CleanGroupName(n.GroupName), group, StringComparison.OrdinalIgnoreCase)).ToList();

                            var groupNode = new NoteFolderNode
                            {
                                Id = $"grp_{subject}_{lessonType}_{group}",
                                Name = group,
                                Icon = "👥",
                                Subject = subject,
                                LessonType = lessonType,
                                GroupName = group,
                                FolderType = NoteFolderType.Group,
                                NoteCount = groupNotes.Count
                            };

                            typeNode.Children.Add(groupNode);
                        }
                    }

                    subjectNode.Children.Add(typeNode);
                }

                rootFolders.Add(subjectNode);
            }

            return rootFolders;
        }

        private static string NormalizeLessonType(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var trimmed = raw.Trim();
            if (trimmed.Contains("Wykład", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("WYK", StringComparison.OrdinalIgnoreCase)) return "WYK";
            if (trimmed.Contains("Laboratorium", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("LAB", StringComparison.OrdinalIgnoreCase)) return "LAB";
            if (trimmed.Contains("Ćwiczenia", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("CW", StringComparison.OrdinalIgnoreCase)) return "CW";
            if (trimmed.Contains("Projekt", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("PROJ", StringComparison.OrdinalIgnoreCase)) return "PROJ";
            if (trimmed.Contains("Lektorat", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("LEKT", StringComparison.OrdinalIgnoreCase)) return "LEKT";
            if (trimmed.Contains("Seminarium", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("SEM", StringComparison.OrdinalIgnoreCase)) return "SEM";
            return trimmed;
        }

        private static string FormatLessonTypeName(string typeCode, bool isEn = false)
        {
            if (isEn)
            {
                return typeCode switch
                {
                    "WYK" => "Lecture",
                    "LAB" => "Laboratory",
                    "CW" => "Exercises",
                    "PROJ" => "Project",
                    "LEKT" => "Language course",
                    "SEM" => "Seminar",
                    _ => typeCode
                };
            }

            return typeCode switch
            {
                "WYK" => "Wykład",
                "LAB" => "Laboratorium",
                "CW" => "Ćwiczenia",
                "PROJ" => "Projekt",
                "LEKT" => "Lektorat",
                "SEM" => "Seminarium",
                _ => typeCode
            };
        }

        private static string GetLessonTypeIcon(string typeCode)
        {
            return typeCode switch
            {
                "WYK" => "🎓",
                "LAB" => "💻",
                "CW" => "📝",
                "PROJ" => "📐",
                "LEKT" => "🗣️",
                "SEM" => "🔬",
                _ => "📂"
            };
        }

        private static string CleanGroupName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var trimmed = raw.Trim();
            if (trimmed.Equals("ALL", StringComparison.OrdinalIgnoreCase)) return "";
            return trimmed;
        }
    }
}
