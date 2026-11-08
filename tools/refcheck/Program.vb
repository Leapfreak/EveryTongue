Imports System.IO
Imports System.Threading
Imports EveryTongue.Server
Imports EveryTongue.Services.Bible
Imports EveryTongue.Services.Models
Imports Microsoft.Extensions.Logging.Abstractions
Imports Microsoft.Extensions.Options

Module Program

    Private _failures As Integer = 0

    Sub Main()
        Dim biblesDir = "C:\Users\Jeremy\Desktop\Source\EveryTongue\EveryTongue\bin\Publish\Bibles"
        Dim svc As New BibleService(
            NullLogger(Of BibleService).Instance,
            Options.Create(New ServerOptions With {.BiblesDirectory = biblesDir}))

        ' The alias index builds on a background task — wait until "Salm 119"
        ' detects (the static English fallback can't resolve "Salm").
        Dim ready = False
        For i = 1 To 120
            If svc.DetectReferencesInText("Salm 119").Count > 0 Then
                ready = True
                Exit For
            End If
            Thread.Sleep(500)
        Next
        If Not ready Then
            Console.WriteLine("FATAL: alias index never became ready")
            Environment.Exit(2)
        End If
        Console.WriteLine("alias index ready")

        ' ── Replay the Jezer 2026-09-06 sequence ──
        Dim ctx As New RefContext()
        Dim opts As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx, .UpdateContext = True}

        Check(svc, opts, "Estem al Salm 119, mireu el que diu.",
              "Ps", 119, 0, 0, "sermon chapter announcement")
        Check(svc, opts, "Salm 119, Verset 36.",
              "Ps", 119, 36, 36, "explicit verse inside the psalm")
        Check(svc, opts, "La primera, Timoteu 6:10 , perquè l'amor al diner és l'arrel de tots els mals.",
              "1Tim", 6, 10, 10, "cross-reference to Timothy")
        Check(svc, opts, "I a més a més, necessitem, com diu el verset 37.",
              "Ps", 119, 37, 37, "THE FIX: bare verse falls back past 1Tim 6 (21 verses) to Ps 119")
        Check(svc, opts, "Versets 38 al 40.",
              "Ps", 119, 38, 40, "THE FIX: spoken range + fallback")

        ' Direct impossible verse degrades to chapter-only.
        Check(svc, opts, "Timoteu 6:37 ho diu.",
              "1Tim", 6, 0, 0, "impossible direct verse degrades to chapter-only")

        ' Invalid range connector keeps the single verse.
        Check(svc, opts, "Salm 119, verset 40 durant 3 dies.",
              "Ps", 119, 40, 40, "unknown connector 'durant' must not create a range")

        ' Verse valid in the last-heard book: no fallback, stays put.
        Dim ctx2 As New RefContext()
        Dim opts2 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx2, .UpdateContext = True}
        Check(svc, opts2, "Estem al Salm 119.", "Ps", 119, 0, 0, "fresh context")
        Check(svc, opts2, "Timoteu 6:10 ens ho diu.", "1Tim", 6, 10, 10, "cross-ref")
        Check(svc, opts2, "Mireu el verset 12.", "1Tim", 6, 12, 12, "verse 12 exists in 1Tim 6 — stays with the last-heard book")

        ' Explicit book mention pins the owner (the preacher's own disambiguation).
        Check(svc, opts2, "El verset 15 del salm.", "Ps", 119, 15, 15, "'del salm' rescues back to the psalm")
        ' A verse that fits NO remembered book emits no link at all.
        Check(svc, opts2, "Mireu el verset 500.", "", 0, 0, 0, "verse fits no remembered book -> no link")
        ' Hyphen ranges in the bare pass are unchanged.
        Check(svc, opts2, "Els versets 5-9 ho diuen.", "Ps", 119, 5, 9, "hyphen range in bare pass")
        ' English re-detection over a translated feed uses the en.json range words.
        Dim optsEn As New RefDetectionOptions With {.LangHint = "en", .Context = ctx2, .UpdateContext = False}
        Check(svc, optsEn, "Look at verses 12 to 14.", "Ps", 119, 12, 14, "English 'to' range against the same room context")

        ' ── Replay the Jezer 2026-09-12 time-garbles ──
        ' Speechmatics heard ca "verset 35" as "7:35" ("set" = 7) three times.
        ' The garble-rescue pass that recovered these was REMOVED 2026-09-18:
        ' the Bible button now reopens at the room's remembered position, so a
        ' garbled verse costs one tap, not a rescue pass. Time-shaped tokens
        ' must produce NO link — clock or garble alike.
        Dim ctx3 As New RefContext()
        Dim opts3 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx3, .UpdateContext = True}
        Check(svc, opts3, "Estem al Salm 119, mireu el que diu.",
              "Ps", 119, 0, 0, "fresh context for the garble replay")
        Check(svc, opts3, "Guia'm per la senda per a 7:35 dels manaments, que jo l'estimo de debò.",
              "", 0, 0, 0, "garbled 'per a 7:35' is NOT rescued (removed 2026-09-18) -> no link")
        Check(svc, opts3, "Per a 7:38 al 40.",
              "", 0, 0, 0, "garbled range is NOT rescued -> no link")
        Check(svc, opts3, "El culte comença a les 7:30.",
              "", 0, 0, 0, "clock time -> no link")
        Check(svc, opts3, "Joan 3:16 ho diu.",
              "John", 3, 16, 16, "cross-ref to John still detects")
        Check(svc, opts3, "Mireu, 7:12.",
              "", 0, 0, 0, "time-shaped token -> no link")

        ' ── Field misses 2026-09-13 / 2026-09-27 (fixed 2026-10-05) ──
        ' Language-neutral only: digits, capitals, caption structure, context, and
        ' words from the locale files (Catalan "u"/"un" = 1 added to Bible_NumberWords
        ' 2026-10-05 for parity with es "uno" / en "one").
        Dim ctx4 As New RefContext()
        Dim opts4 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx4, .UpdateContext = True}
        Check(svc, opts4, "Romans 8 39.",
              "Rom", 8, 39, 39, "second number is evidence for an ordinary-word name, and is the verse")
        Check(svc, opts4, "Joan 1, 29.",
              "John", 1, 29, 29, "verse after a comma, no colon")
        Check(svc, opts4, "Joan 1, 41 42.",
              "John", 1, 41, 42, "third number ends a verse range")
        Check(svc, opts4, "Guardarà els vostres pensaments, Filipencs 4, 6 7.",
              "Phil", 4, 6, 7, "chapter, verse range with commas and spaces")
        Check(svc, opts4, "Joan 1, 60.",
              "John", 1, 0, 0, "verse 60 does not exist in John 1 (51) -> chapter only")
        Check(svc, opts4, "Joan 1, 5 3.",
              "John", 1, 5, 5, "range end lower than the start -> single verse")
        Check(svc, opts4, "Joan 1. 29 persones hi eren.",
              "John", 1, 0, 0, "a full stop ends it -> chapter only")
        Check(svc, opts4, "Joan 1, 3:16.",
              "John", 1, 0, 0, "a number followed by ':' is the next reference, not a verse")
        Check(svc, opts4, "amb el salm 119 que ja vàrem escoltar.",
              "Ps", 119, 0, 0, "lowercase spoken book name from the locale mid-sentence")
        Check(svc, opts4, "I lost my job 3 years ago.",
              "", 0, 0, 0, "lowercase book name that is NOT a locale spoken name -> no link")
        Check(svc, opts4, "marc 3 gols.",
              "", 0, 0, 0, "lowercase 'marc' -> no link")
        Check(svc, opts4, "Llegim Jeremies capítol 31.",
              "Jer", 31, 0, 0, "locale chapter word with no comma")
        Check(svc, opts4, "Leemos Mateo capítulo 5.",
              "Mat", 5, 0, 0, "Spanish locale chapter word with no comma")
        Check(svc, opts4, "Veniu i ho veureu. Joan.",
              "", 0, 0, 0, "caption ends with a book name (no reference yet)")
        Check(svc, opts4, "1 39 .",
              "John", 1, 39, 39, "split reference: next caption starts with two numbers")
        Check(svc, opts4, "l'Evangeli de Joan.",
              "", 0, 0, 0, "caption ends with a book name again")
        Check(svc, opts4, "El capítol 1, versets del 35 al 42.",
              "John", 1, 0, 0, "split reference: next caption starts with a locale chapter word")
        Check(svc, opts4, "Tu ets Simó, fill de Joan.",
              "", 0, 0, 0, "name at the end of a caption ...")
        Check(svc, opts4, "3 anys després va tornar.",
              "", 0, 0, 0, "... then a lone number is NOT a split reference")
        ' Catalan counting form "u" = 1 (as es "uno", en "one"); "un"/"una" are the article.
        Check(svc, opts4, "Llegim Joan, capítol u.",
              "John", 1, 0, 0, "Catalan 'u' after a chapter word")
        Check(svc, opts4, "Joan 3, verset u.",
              "John", 3, 1, 1, "Catalan 'u' after a verse word")
        ' Short number words after a book name: read only when another number follows
        ' (book + chapter + verse shape).
        Check(svc, opts4, "Que busqueu Joan, un 38.",
              "John", 1, 38, 38, "Catalan 'un' + number after a book (field 2026-09-27)")
        Check(svc, New RefDetectionOptions With {.LangHint = "es"}, "Leemos Juan uno, 38.",
              "John", 1, 38, 38, "Spanish 'uno' + number after a book")
        Check(svc, New RefDetectionOptions With {.LangHint = "en"}, "Read John two 3.",
              "John", 2, 3, 3, "English 'two' + number after a book")
        Check(svc, opts4, "Va venir Joan un dia.",
              "", 0, 0, 0, "'un' (the article) with no number after it -> no link")
        Check(svc, opts4, "Ho va dir Joan nou vegades.",
              "", 0, 0, 0, "'nou' with no number after it -> no link")
        Check(svc, opts4, "Ho va dir Joan u. 38 persones hi eren.",
              "", 0, 0, 0, "the second number is in the next sentence -> no link")
        ' A lowercase locale ordinal before a capitalized book name, chapter only: detected
        ' in v2.16, lost in 2.17 by the lowercase-name rule (review 2026-10-18).
        Check(svc, New RefDetectionOptions With {.LangHint = "en"}, "Turn to first Corinthians 13.",
              "1Cor", 13, 0, 0, "English lowercase ordinal + book + chapter")
        Check(svc, opts4, "Llegim primera Corintis 13.",
              "1Cor", 13, 0, 0, "Catalan lowercase ordinal + book + chapter")
        ' ... but words between the ordinal and the name are prose, not "1 John" (review 2026-10-18).
        Check(svc, New RefDetectionOptions With {.LangHint = "en"}, "The first time we read John 3 it changed me.",
              "", 0, 0, 0, "ordinal far from the name -> not 1 John (en)")
        Check(svc, opts4, "La primera vegada que vaig llegir Joan 3, em va canviar.",
              "", 0, 0, 0, "ordinal far from the name -> not 1 John (ca)")
        Check(svc, New RefDetectionOptions With {.LangHint = "es"}, "Hoy es la segunda vez que leemos Pedro 2 este mes.",
              "", 0, 0, 0, "ordinal far from the name -> not 2 Peter (es)")
        Check(svc, New RefDetectionOptions With {.LangHint = "en"}, "Jesus asked first of all Peter 3 times.",
              "", 0, 0, 0, "ordinal far from the name -> not 1 Peter (en)")
        Check(svc, New RefDetectionOptions With {.LangHint = "en"}, "the second kings 2 of them",
              "", 0, 0, 0, "lowercase ordinal + lowercase name -> no link")
        ' Split reference whose chapter is a spoken number: the whole word is underlined.
        Check(svc, opts4, "l'Evangeli de Joan.",
              "", 0, 0, 0, "caption ends with a book name (underline case)")
        Check(svc, opts4, "El capítol tres.",
              "John", 3, 0, 0, "split reference with a spoken chapter number", wantText:="capítol tres")
        ' Split reference after too long a gap: no link (a "1, 2, 3" mic test after the service).
        Check(svc, opts4, "Veniu i ho veureu. Joan.",
              "", 0, 0, 0, "caption ends with a book name (time-limit case)")
        ctx4.PendingBookAtUtc = DateTime.UtcNow.AddMinutes(-5)
        Check(svc, opts4, "1 39 .",
              "", 0, 0, 0, "split reference 5 minutes later -> no link")

        ' A passing mention of another chapter of the same book must not erase
        ' the chapter being read (2026-09-13: "salm 1" inside a Psalm 119 sermon).
        Dim ctx5 As New RefContext()
        Dim opts5 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx5, .UpdateContext = True}
        Check(svc, opts5, "Estem al Salm 119.",
              "Ps", 119, 0, 0, "sermon psalm")
        Check(svc, opts5, "Ens ressona al principi del salm 1.",
              "Ps", 1, 0, 0, "passing mention of Psalm 1")
        Check(svc, opts5, "El verset 7 diu.",
              "Ps", 119, 7, 7, "verse 7 does not exist in Psalm 1 -> back to Psalm 119")
        Check(svc, opts5, "I el verset 165 diu.",
              "Ps", 119, 165, 165, "stays with Psalm 119")

        ' ── Field misses 2026-10-11 .. 2026-11-08 (fixed 2026-11-09) ──
        ' Real captions in their real order, with the real gaps (NowUtc), from five services
        ' replayed through the detector. Three general rules: a book named without a number
        ' owns a following bare chapter word for 60 s; "Marcos en el capítulo" resolves like
        ' "Marcos, en el capítulo"; a spoken range word ends a verse range with no colon.
        Dim t0 = New DateTime(2026, 10, 25, 11, 25, 28, DateTimeKind.Utc)
        Dim ctx6 As New RefContext()
        Dim opts6 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx6, .UpdateContext = True}
        Check(svc, At(opts6, t0, 0), "Us porto a l'Evangeli de Lluc,",
              "", 0, 0, 0, "book named without a number (2026-10-25)")
        Feed(svc, At(opts6, t0, 3), "El primer pas on veiem una taula.")
        Check(svc, At(opts6, t0, 3), "Capítol 5.",
              "Luk", 5, 0, 0, "bare chapter belongs to the book named 3 s before, a caption in between")
        Check(svc, At(opts6, t0, 7), "Capítol cinc versets del 27 al 32.",
              "Luk", 5, 0, 0, "spoken chapter number")
        Check(svc, At(opts6, t0, 30), "Hi ha un paralític i els cura, i de seguit, ja en el capítol 5, diu això.",
              "Luk", 5, 0, 0, "chapter word mid-caption, 30 s after the name")
        Check(svc, At(opts6, t0, 176), "És molt interessant si rellegiu el verset 29.",
              "Luk", 5, 29, 29, "bare verse then resolves against that chapter (Levi's banquet, Luke 5:29)")
        Feed(svc, At(opts6, t0, 379), "Avancem amb Lluc.")
        Check(svc, At(opts6, t0, 381), "Us porto el capítol 7.",
              "Luk", 7, 0, 0, "chapter after two ordinary words")
        Check(svc, At(opts6, t0, 389), "Lluc 7 36 al 50.",
              "Luk", 7, 36, 50, "range word ends a verse range with no colon")
        Feed(svc, At(opts6, t0, 607), "Avancem a l'Evangeli de Lluc.")
        Check(svc, At(opts6, t0, 609), "Anem al capítol 14.",
              "Luk", 14, 0, 0, "named book wins over the remembered Luke 7")
        Check(svc, At(opts6, t0, 611), "Capítol 14 de Lluc.",
              "Luk", 14, 0, 0, "book named after the chapter in the same caption")
        Check(svc, At(opts6, t0, 614), "Versets 1 i 2 i després.",
              "Luk", 14, 1, 2, "verses follow Luke 14 (was Luke 7:1-2, a wrong link)")

        ' The 60 s window, the chapter check, and no named book at all.
        Dim ctx7 As New RefContext()
        Dim opts7 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx7, .UpdateContext = True}
        Feed(svc, At(opts7, t0, 0), "Avancem amb Lluc.")
        Check(svc, At(opts7, t0, 90), "Anem al capítol 3.",
              "", 0, 0, 0, "named 90 s before -> too old, no link")
        Feed(svc, At(opts7, t0, 100), "Avancem amb Lluc.")
        Check(svc, At(opts7, t0, 102), "Anem al capítol 30.",
              "", 0, 0, 0, "Luke has 24 chapters -> no link")
        Dim ctx8 As New RefContext()
        Dim opts8 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx8, .UpdateContext = True}
        Check(svc, At(opts8, t0, 0), "Anem al capítol 14.",
              "", 0, 0, 0, "no book named -> no link")
        Feed(svc, At(opts8, t0, 10), "Jo voldria en Joan Marc, tu m'acompanyés.")
        Check(svc, At(opts8, t0, 20), "Com a mínim tres vegades.",
              "", 0, 0, 0, "a person called Joan Marc, then no chapter word -> no link")

        ' 2026-10-18 (es): the service's main reading, no comma before the chapter word.
        ' Short connectors between the verse word and the number - structure only, the
        ' same 1-3 letter rule as before a chapter word (fixed 2026-11-09).
        Dim ctx10 As New RefContext()
        Dim opts10 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx10, .UpdateContext = True}
        Feed(svc, At(opts10, t0, 0), "Us porto a l'Evangeli de Lluc,")
        CheckLast(svc, At(opts10, t0, 7), "Capítol cinc versets del 27 al 32.",
              "Luk", 5, 27, 32, "'versets del 27 al 32' (2026-10-25)")
        Feed(svc, At(opts10, t0, 379), "Avancem amb Lluc.")
        Feed(svc, At(opts10, t0, 381), "Us porto el capítol 7.")
        Check(svc, At(opts10, t0, 384), "Els versets del 36 al 50.",
              "Luk", 7, 36, 50, "bare 'versets del 36 al 50' against the chapter just found")
        Check(svc, New RefDetectionOptions With {.LangHint = "ca", .Context = New RefContext(), .UpdateContext = True},
              "Joan Capítol 13, versets de l'1 al 17.",
              "John", 13, 1, 17, "elided 'de l'1' (2026-11-08)")
        Dim ctx11 As New RefContext()
        Dim opts11 As New RefDetectionOptions With {.LangHint = "ca", .Context = ctx11, .UpdateContext = True}
        Feed(svc, opts11, "l'Evangeli de Joan.")
        CheckLast(svc, opts11, "El capítol 1, versets del 35 al 42.",
              "John", 1, 35, 42, "'versets del 35 al 42' after a split reference (2026-09-27)")

        Dim ctx9 As New RefContext()
        Dim opts9 As New RefDetectionOptions With {.LangHint = "es", .Context = ctx9, .UpdateContext = True}
        Dim reading18 = "Así que si no os lo queréis perder, coged vuestro teléfono, vuestra Biblia y buscar en el Evangelio de Marcos en el capítulo ocho y empezaremos a leer desde el versículo 27."
        Check(svc, opts9, reading18,
              "Mar", 8, 0, 0, "'Marcos en el capítulo ocho' resolves like 'Marcos, en el capítulo ocho'")
        CheckLast(svc, New RefDetectionOptions With {.LangHint = "es", .Context = New RefContext(), .UpdateContext = True}, reading18,
              "Mar", 8, 27, 27, "... and the verse in the same caption")

        ' 2026-10-11: comma before the range word.
        CheckLast(svc, New RefDetectionOptions With {.LangHint = "ca", .Context = New RefContext(), .UpdateContext = True},
              "Evangeli segons Sant Lluc, amb el capítol 9, versets del 57 al 62, l'Evangeli de Lluc, capítol 9, versets 57, al 62.",
              "Luk", 9, 57, 62, "'versets 57, al 62' is a range")
        Check(svc, New RefDetectionOptions With {.LangHint = "ca"}, "Salm 119, verset 40, durant 3 dies.",
              "Ps", 119, 40, 40, "comma + unknown connector 'durant' -> still no range")

        ' ── Typed lookups (ParseReferenceAsync) after the static-table removal ──
        CheckParse(svc, "Salms 23", "Ps", 230, 23, "typed Catalan title resolves via the derived index")
        CheckParse(svc, "Ps 23", "Ps", 230, 23, "typed wire code resolves via StandardBookNumbers")
        CheckParse(svc, "1 Corinthians 13", "1Cor", 530, 13, "typed English name resolves via locale fallback names")

        ' ── Zero Bibles installed: locale Bible_BookNames IS the fallback ──
        ' The alias index is class-shared, so this section must stay LAST:
        ' rebuilding from an empty dir replaces the Bible-derived index.
        Dim emptyDir = Path.Combine(Path.GetTempPath(), "refcheck-empty-bibles")
        Directory.CreateDirectory(emptyDir)
        Dim svcEmpty As New BibleService(
            NullLogger(Of BibleService).Instance,
            Options.Create(New ServerOptions With {.BiblesDirectory = emptyDir}))
        ' German names exist ONLY in the German Bible (no de.json) — when
        ' "Johannes 3" stops detecting, the locale-only rebuild has landed.
        Dim rebuilt = False
        For i = 1 To 120
            If svcEmpty.DetectReferencesInText("Johannes 3").Count = 0 Then
                rebuilt = True
                Exit For
            End If
            Thread.Sleep(500)
        Next
        If Not rebuilt Then
            Console.WriteLine("FATAL: locale-only alias index never replaced the Bible-derived one")
            Environment.Exit(2)
        End If
        Check(svcEmpty, Nothing, "John 3:16 says it plainly.",
              "John", 3, 16, 16, "NO Bibles: English detection via en.json Bible_BookNames")
        Check(svcEmpty, Nothing, "Estem al Salm 119.",
              "Ps", 119, 0, 0, "NO Bibles: Catalan detection via ca.json locale names")

        If _failures = 0 Then
            Console.WriteLine("ALL CHECKS PASSED")
        Else
            Console.WriteLine($"{_failures} CHECK(S) FAILED")
            Environment.Exit(1)
        End If
    End Sub

    Private Sub CheckParse(svc As BibleService, reference As String,
                           book As String, bookNumber As Integer, chapter As Integer, label As String)
        Dim r = svc.ParseReferenceAsync(reference).Result
        Dim ok = r.IsValid AndAlso r.Book = book AndAlso r.BookNumber = bookNumber AndAlso r.Chapter = chapter
        Dim got = If(r.IsValid, $"{r.Book}({r.BookNumber}) {r.Chapter}", "invalid")
        Dim tag = If(ok, "PASS", "FAIL")
        If Not ok Then _failures += 1
        Console.WriteLine($"{tag}  [{label}] ""{reference}"" -> {got} (want {book}({bookNumber}) {chapter})")
    End Sub

    ''' <summary>The options with the caption time set <paramref name="seconds"/> after <paramref name="t0"/>.</summary>
    Private Function At(opts As RefDetectionOptions, t0 As DateTime, seconds As Integer) As RefDetectionOptions
        opts.NowUtc = t0.AddSeconds(seconds)
        Return opts
    End Function

    ''' <summary>A caption between the checked ones (it still updates the context).</summary>
    Private Sub Feed(svc As BibleService, opts As RefDetectionOptions, text As String)
        svc.DetectReferencesInText(text, opts)
    End Sub

    ''' <summary>Like Check, but compares the LAST reference ("chapter, then verses" captions give two).</summary>
    Private Sub CheckLast(svc As BibleService, opts As RefDetectionOptions, text As String,
                          book As String, chapter As Integer, vStart As Integer, vEnd As Integer, label As String)
        Dim refs = svc.DetectReferencesInText(text, opts)
        Dim got = "none"
        Dim ok = False
        If refs.Count > 0 Then
            Dim r = refs(refs.Count - 1).Reference
            got = $"{r.Book} {r.Chapter}:{r.VerseStart}-{r.VerseEnd}"
            ok = r.Book = book AndAlso r.Chapter = chapter AndAlso r.VerseStart = vStart AndAlso r.VerseEnd = vEnd
        End If
        Dim tag = If(ok, "PASS", "FAIL")
        If Not ok Then _failures += 1
        Console.WriteLine($"{tag}  [{label}] ""{text}"" -> last {got} (want {book} {chapter}:{vStart}-{vEnd})")
    End Sub

    Private Sub Check(svc As BibleService, opts As RefDetectionOptions, text As String,
                      book As String, chapter As Integer, vStart As Integer, vEnd As Integer,
                      label As String, Optional wantText As String = Nothing)
        Dim refs = svc.DetectReferencesInText(text, opts)
        Dim got = "none"
        Dim ok = (book = "" AndAlso refs.Count = 0)
        If refs.Count > 0 Then
            Dim r = refs(0).Reference
            got = $"{r.Book} {r.Chapter}:{r.VerseStart}-{r.VerseEnd}"
            ok = r.Book = book AndAlso r.Chapter = chapter AndAlso
                 r.VerseStart = vStart AndAlso r.VerseEnd = vEnd
            If wantText IsNot Nothing Then
                got &= $" text=""{refs(0).MatchedText}"""
                ok = ok AndAlso refs(0).MatchedText = wantText
            End If
        End If
        Dim tag = If(ok, "PASS", "FAIL")
        If Not ok Then _failures += 1
        Console.WriteLine($"{tag}  [{label}] ""{text}"" -> {got} (want {book} {chapter}:{vStart}-{vEnd})")
    End Sub

End Module
