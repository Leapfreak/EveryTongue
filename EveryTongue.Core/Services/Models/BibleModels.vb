Namespace Services.Models
    ''' <summary>
    ''' A Bible translation (e.g. ESV, RVR1960, NVI).
    ''' </summary>
    Public Class BibleTranslation
        Public Property Id As String
        Public Property Name As String
        Public Property Language As String
        Public Property Abbreviation As String
        Public Property Copyright As String
    End Class

    ''' <summary>
    ''' A book in a Bible translation with its localized name.
    ''' </summary>
    Public Class BibleBook
        Public Property Number As Integer
        Public Property ShortName As String
        Public Property LongName As String
        Public Property Chapters As Integer
    End Class

    ''' <summary>
    ''' A chapter of a Bible book with all its verses.
    ''' </summary>
    Public Class BibleChapter
        Public Property TranslationId As String
        Public Property Book As String
        Public Property Chapter As Integer
        Public Property Verses As List(Of BibleVerse)
        ''' <summary>Universal book_number the requested book resolved to (0 = not found).
        ''' The request may name the book by a wire code ("Mar") that is not this
        ''' Bible's own short_name ("Mrk"), so clients match books by this number.</summary>
        Public Property BookNumber As Integer
        ''' <summary>This Bible's long name for the book ("" when not found).</summary>
        Public Property BookName As String = ""
        ''' <summary>Chapters the book has in this Bible (0 when not found).</summary>
        Public Property ChapterCount As Integer
    End Class

    ''' <summary>
    ''' A single Bible verse.
    ''' </summary>
    Public Class BibleVerse
        Public Property Book As String
        Public Property Chapter As Integer
        Public Property Verse As Integer
        Public Property Text As String
    End Class

    ''' <summary>
    ''' Search result from Bible full-text search.
    ''' </summary>
    Public Class BibleSearchResult
        Public Property TranslationId As String
        Public Property Book As String
        ''' <summary>Universal book_number - clients open the result's chapter by this.</summary>
        Public Property BookNumber As Integer
        Public Property Chapter As Integer
        Public Property Verse As Integer
        Public Property Text As String
        Public Property Rank As Double
    End Class

    ''' <summary>
    ''' Parsed Bible reference (e.g. "John 3:16" or "Romans 8:28-30").
    ''' </summary>
    Public Class BibleReference
        Public Property Book As String
        Public Property BookNumber As Integer  ' resolved book_number from DB (e.g. 500=John)
        Public Property Chapter As Integer
        Public Property VerseStart As Integer
        Public Property VerseEnd As Integer
        Public Property IsValid As Boolean
    End Class

    ''' <summary>
    ''' A Bible reference detected in transcription text.
    ''' </summary>
    Public Class DetectedReference
        Public Property Reference As BibleReference
        Public Property MatchedText As String
        Public Property StartIndex As Integer
        Public Property Length As Integer
        ''' <summary>Resolved from the room's reading context (bare "versículo N"
        ''' against the last-heard book/chapter) rather than a full spoken reference.</summary>
        Public Property FromContext As Boolean
    End Class

    ''' <summary>
    ''' Per-room reading context for bare-verse resolution ("versículo 18" =
    ''' the book/chapter the room last heard). Holds a small per-book memory so
    ''' the preacher's own disambiguation ("versículo 15 del salmo" right after
    ''' citing Matthew) can steer recency back to the expounded text.
    ''' Mutated only by DetectReferencesInText; callers keep one per room.
    ''' </summary>
    Public Class RefContext
        Public Class BookEntry
            Public Property BookCode As String
            Public Property Chapter As Integer
            ''' <summary>Last verse heard for this book (0 = chapter only) — the
            ''' "return to where the reading was" anchor for the Bible button.</summary>
            Public Property Verse As Integer
            Public Property LastSeenUtc As DateTime
            ''' <summary>Earlier chapters heard for this book, most recent first (at most
            ''' <see cref="MaxPreviousChapters"/>). A passing mention of another chapter
            ''' ("al principi del salm 1" inside a Psalm 119 sermon) must not erase the
            ''' chapter being read: a verse that does not exist in the new chapter falls
            ''' back to these.</summary>
            Public ReadOnly Property PreviousChapters As New List(Of Integer)
        End Class
        Public Const MaxPreviousChapters As Integer = 4
        ''' <summary>bookNumber → last chapter+timestamp heard for that book.</summary>
        Public ReadOnly Property Books As New Dictionary(Of Integer, BookEntry)
        ''' <summary>bookNumber of the most recently heard (or rescued) reference; 0 = none.</summary>
        Public Property LastBook As Integer
        Public Const MaxBooks As Integer = 8
        ''' <summary>book_number named at the very END of the previous caption with no
        ''' number after it ("... l'Evangeli de Joan." / "Veniu i ho veureu. Joan."),
        ''' 0 = none. The STT often puts the numbers in the next caption; that caption
        ''' may complete the reference. Replaced by every caption.</summary>
        Public Property PendingBookNumber As Integer
        ''' <summary>The pending name is also an ordinary word: completing it needs a chapter word.</summary>
        Public Property PendingBookAmbiguous As Boolean
        ''' <summary>When the pending name was heard. The second half of a split reference
        ''' follows within seconds; a "next caption" hours later (a microphone test "1, 2, 3"
        ''' after the service) must not complete it.</summary>
        Public Property PendingBookAtUtc As DateTime
        ''' <summary>book_number of the last book named WITHOUT a number ("Avancem amb
        ''' Lluc."), 0 = none. A bare chapter word + number heard within the split-reference
        ''' window belongs to it.</summary>
        Public Property NamedBookNumber As Integer
        ''' <summary>When the named book was heard.</summary>
        Public Property NamedBookAtUtc As DateTime
    End Class

    ''' <summary>Options for reference detection over live caption text.</summary>
    Public Class RefDetectionOptions
        ''' <summary>Caption language (any code form) — scopes number-word
        ''' substitution so one language's number word can't fire inside
        ''' another language's text (es "once"=11 vs English "once").</summary>
        Public Property LangHint As String
        ''' <summary>Reading context to resolve bare verse references against; Nothing = off.</summary>
        Public Property Context As RefContext
        ''' <summary>Whether full detections may update the context (re-detection
        ''' passes over translated text must not).</summary>
        Public Property UpdateContext As Boolean = True
        ''' <summary>When the caption was heard; Nothing = now. Replays (tools/refcheck,
        ''' log corpora) pass the recorded time so the time windows behave as live.</summary>
        Public Property NowUtc As DateTime?
    End Class
End Namespace
