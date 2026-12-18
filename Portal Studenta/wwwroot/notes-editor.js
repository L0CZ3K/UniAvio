/**
 * ==============================================================================
 * UniAvio - High-Performance WYSIWYG Note Editor & IDE Syntax Highlighter
 * ==============================================================================
 * Provides native-like rich-text editing with:
 * - Tokenized inline image management (preventing heavy Base64 in HTML persistence)
 * - Interactive checklist management with keyboard handling (Enter / Backspace)
 * - Multi-language syntax highlighting for code snippets (C#, Python, SQL, JS, etc.)
 * - Text styling, headings, and color highlighting
 * - Debounced change notifications via Blazor JSInterop
 * ==============================================================================
 */

window.notesEditor = {
    debounceTimer: null,
    _codeHighlightTimer: null,
    _isComposing: false,
    currentDotNetHelper: null,
    editorEl: null,
    currentNoteId: null,
    savedRange: null,
    hasDirtyChanges: false,
    _selectionChangeHandler: null,

    CODE_LANGUAGES: [
        { value: 'C#', label: 'C#' },
        { value: 'C++', label: 'C / C++' },
        { value: 'Python', label: 'Python' },
        { value: 'JavaScript', label: 'JS / TS' },
        { value: 'SQL', label: 'SQL' },
        { value: 'HTML', label: 'HTML / CSS' },
        { value: 'JSON', label: 'JSON' },
        { value: 'Bash', label: 'Bash' }
    ],

    normalizeCodeLang: function (lang) {
        var raw = (lang || '').trim();
        var lower = raw.toLowerCase();
        if (!lower || lower === 'cs' || lower === 'csharp' || lower === 'c#' || lower === 'java') return 'C#';
        if (lower === 'c' || lower === 'cpp' || lower === 'c++' || lower === 'c / c++') return 'C++';
        if (lower === 'py' || lower === 'python') return 'Python';
        if (lower === 'js' || lower === 'ts' || lower === 'javascript' || lower === 'typescript' || lower === 'js / ts') return 'JavaScript';
        if (lower === 'sql') return 'SQL';
        if (lower === 'html' || lower === 'css' || lower === 'xml' || lower === 'html / css' || lower === 'html/xml') return 'HTML';
        if (lower === 'json') return 'JSON';
        if (lower === 'bash' || lower === 'sh' || lower === 'shell' || lower === 'zsh') return 'Bash';
        return 'C#';
    },

    /**
     * Saves the current active selection range inside the editor.
     */
    saveSelection: function () {
        var sel = window.getSelection();
        if (sel && sel.rangeCount > 0 && this.editorEl) {
            var r = sel.getRangeAt(0);
            if (this.editorEl.contains(r.commonAncestorContainer)) {
                this.savedRange = r.cloneRange();
            }
        }
    },

    /**
     * Sanitizes editor HTML before serializing to SQLite storage.
     * Strips heavy inline Base64 data URIs from image elements while preserving
     * the 'data-attachment-id' attribute for lazy resolution on load.
     */
    getCleanContent: function () {
        if (!this.editorEl) return '';
        var clone = this.editorEl.cloneNode(true);

        // Usuń ciężkie atrybuty src z obrazów powiązanych z załącznikami (pozostawiając token data-attachment-id)
        var inlineImages = clone.querySelectorAll('img[data-attachment-id]');
        for (var i = 0; i < inlineImages.length; i++) {
            inlineImages[i].removeAttribute('src');
        }

        // Zabezpieczenie przed ciężkimi inline data:image/... wklejonymi bezpośrednio ze schowka
        var allImgs = clone.querySelectorAll('img');
        for (var j = 0; j < allImgs.length; j++) {
            var src = allImgs[j].getAttribute('src') || '';
            if (src.length > 500 && src.indexOf('data:image') === 0) {
                allImgs[j].removeAttribute('src');
            }
        }
        return clone.innerHTML;
    },

    /**
     * Notifies Blazor C# component that editor content was modified.
     */
    notifyContentChanged: function () {
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
        this.hasDirtyChanges = false;
        if (this.currentDotNetHelper && this.editorEl && this.currentNoteId) {
            var cleanHtml = this.getCleanContent();
            this.currentDotNetHelper.invokeMethodAsync('OnEditorContentChanged', this.currentNoteId, cleanHtml);
        }
    },

    /**
     * Flushes any pending debounced editor content immediately to Blazor.
     */
    flush: function () {
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
        if (this.hasDirtyChanges && this.currentDotNetHelper && this.editorEl && this.currentNoteId) {
            this.hasDirtyChanges = false;
            var cleanHtml = this.getCleanContent();
            var targetNoteId = this.currentNoteId;
            return this.currentDotNetHelper.invokeMethodAsync('OnEditorContentChanged', targetNoteId, cleanHtml);
        }
        return Promise.resolve();
    },

    /**
     * Consumes current editor HTML synchronously before switching or disposing.
     */
    consumeContent: function (expectedNoteId) {
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
        this.hasDirtyChanges = false;
        if (!this.editorEl || (expectedNoteId && this.currentNoteId !== expectedNoteId)) {
            return null;
        }
        return this.getCleanContent();
    },

    /**
     * Returns whether the editor currently has unsaved dirty changes.
     */
    hasPendingChanges: function () {
        return !!this.hasDirtyChanges;
    },

    /**
     * Detaches global listeners and clears references when component disposes.
     */
    detach: function () {
        this.stopWebcamPreview();
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
        clearTimeout(this._codeHighlightTimer);
        this._codeHighlightTimer = null;
        this._isComposing = false;
        this.hasDirtyChanges = false;
        if (this._selectionChangeHandler) {
            document.removeEventListener('selectionchange', this._selectionChangeHandler);
            this._selectionChangeHandler = null;
        }
        this.editorEl = null;
        this.currentDotNetHelper = null;
        this.currentNoteId = null;
        this.savedRange = null;
    },

    /**
     * Initializes the editor event handlers, keyboard shortcuts, and selection monitors.
     */
    init: function (editorEl, dotNetHelper, noteId) {
        if (!editorEl) return;
        this.editorEl = editorEl;
        this.currentDotNetHelper = dotNetHelper;
        if (noteId !== undefined && noteId !== null) {
            this.currentNoteId = noteId;
        }

        var self = this;

        // Aktualizacja stanów przycisków paska narzędzi i utrwalanie pozycji kursora (bez duplikowania listenera)
        if (this._selectionChangeHandler) {
            document.removeEventListener('selectionchange', this._selectionChangeHandler);
        }
        this._selectionChangeHandler = function () {
            self.updateToolbarStates();
            self.saveSelection();
        };
        document.addEventListener('selectionchange', this._selectionChangeHandler);

        if (editorEl.__notesBound === true) {
            return;
        }
        editorEl.__notesBound = true;

        editorEl.addEventListener('compositionstart', function () {
            self._isComposing = true;
        });
        editorEl.addEventListener('compositionend', function () {
            self._isComposing = false;
            var activeCode = self.getActiveCodeElement();
            if (activeCode) {
                self.rehighlightCodePreservingCaret(activeCode);
            }
        });

        // Nasłuchiwanie zmian w treści z debouncem 500ms + płynne podświetlanie składni na żywo
        editorEl.oninput = function () {
            self.hasDirtyChanges = true;
            var activeCode = self.getActiveCodeElement();
            if (activeCode && !self._isComposing) {
                clearTimeout(self._codeHighlightTimer);
                self._codeHighlightTimer = setTimeout(function () {
                    self.rehighlightCodePreservingCaret(activeCode);
                }, 45);
            }
            clearTimeout(self.debounceTimer);
            self.debounceTimer = setTimeout(function () {
                self.notifyContentChanged();
            }, 500);
        };

        editorEl.addEventListener('mouseup', function () { self.saveSelection(); });
        editorEl.addEventListener('keyup', function () { self.saveSelection(); });
        editorEl.addEventListener('blur', function () {
            self.saveSelection();
            self.flush().catch(function () {});
        });
        editorEl.addEventListener('touchend', function () { self.saveSelection(); });

        // Wklejanie ze schowka (sanitizacja HTML/tekstu oraz obsługa obrazów z limitem rozmiaru 15 MB)
        editorEl.addEventListener('paste', function (e) {
            var clipboardData = e.clipboardData || window.clipboardData;
            if (!clipboardData) return;

            // Wewnątrz bloku kodu zawsze wklejaj czysty tekst i odświeżaj kolorowanie składni
            var activeCode = self.getActiveCodeElement();
            if (activeCode) {
                e.preventDefault();
                var codePlain = (clipboardData.getData('text/plain') || '').replace(/\r\n?/g, '\n');
                if (codePlain) {
                    self.insertPlainTextInCode(activeCode, codePlain);
                    self.notifyContentChanged();
                }
                return;
            }

            var MAX_PASTED_IMAGE_BYTES = 15 * 1024 * 1024;
            var ALLOWED_IMAGE_TYPES = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'];

            var items = clipboardData.items;
            if (items) {
                for (var i = 0; i < items.length; i++) {
                    if (items[i].type && items[i].type.indexOf('image/') === 0) {
                        e.preventDefault();
                        var mime = items[i].type.toLowerCase();
                        if (ALLOWED_IMAGE_TYPES.indexOf(mime) === -1) {
                            return;
                        }
                        var file = items[i].getAsFile();
                        if (file && file.size > 0 && file.size <= MAX_PASTED_IMAGE_BYTES) {
                            self.saveSelection();
                            var reader = new FileReader();
                            reader.onload = function (evt) {
                                var base64 = evt.target.result;
                                if (self.currentDotNetHelper) {
                                    self.currentDotNetHelper.invokeMethodAsync('OnClipboardImagePasted', base64, mime, file.name || 'wklejony_obraz.png');
                                }
                            };
                            reader.readAsDataURL(file);
                        }
                        return;
                    }
                }
            }

            e.preventDefault();
            var pastedHtml = clipboardData.getData('text/html');
            if (pastedHtml && pastedHtml.trim().length > 0) {
                var safeHtml = self.sanitizeHtml(pastedHtml);
                if (safeHtml) {
                    document.execCommand('insertHTML', false, safeHtml);
                    self.notifyContentChanged();
                    return;
                }
            }

            var plainText = clipboardData.getData('text/plain') || '';
            if (plainText) {
                document.execCommand('insertText', false, plainText);
                self.notifyContentChanged();
            }
        });

        // Obsługa klawiszy (Enter/Tab w blokach kodu, Enter w checklistach, skróty Cmd/Ctrl)
        editorEl.onkeydown = function (e) {
            var isMac = navigator.platform.toUpperCase().indexOf('MAC') >= 0;
            var modKey = isMac ? e.metaKey : e.ctrlKey;

            // Skrót aparatu zdalnego (Cmd+Shift+C lub Cmd+Shift+P)
            if (modKey && e.shiftKey && (e.key === 'c' || e.key === 'C' || e.key === 'p' || e.key === 'P')) {
                e.preventDefault();
                self.saveSelection();
                if (self.currentDotNetHelper) {
                    self.currentDotNetHelper.invokeMethodAsync('TriggerRemoteCameraShortcut');
                }
                return;
            }

            // Obsługa Tab oraz Enter (z automatycznym wcięciem) wewnątrz <code>
            var activeCode = self.getActiveCodeElement();
            if (activeCode) {
                if (e.key === 'Tab') {
                    e.preventDefault();
                    self.insertPlainTextInCode(activeCode, '    ');
                    self.scheduleSave();
                    return;
                }
                if (e.key === 'Enter') {
                    e.preventDefault();
                    if (modKey) {
                        var card = self.closest(activeCode, '.notes-code-card, .code-block-wrapper');
                        if (card) {
                            self.moveCaretOutsideCodeBlock(card);
                            self.notifyContentChanged();
                        }
                        return;
                    }
                    var bounds = self.getCaretSelectionOffsetsWithin(activeCode);
                    var currentText = self.getCodePlainText(activeCode);
                    var offset = bounds ? bounds.start : currentText.length;
                    var lastNewline = currentText.lastIndexOf('\n', Math.max(0, offset - 1));
                    var lineBeforeCaret = currentText.slice(lastNewline + 1, offset);
                    var indentMatch = lineBeforeCaret.match(/^[ \t]*/);
                    var indent = indentMatch ? indentMatch[0] : '';
                    self.insertPlainTextInCode(activeCode, '\n' + indent);
                    self.scheduleSave();
                    return;
                }
            }

            // Klawisze skrótów formatowania (Cmd+B, Cmd+I, Cmd+U)
            if (modKey && !e.shiftKey && !e.altKey) {
                if (e.key === 'b' || e.key === 'B') {
                    e.preventDefault();
                    self.exec('bold');
                    return;
                }
                if (e.key === 'i' || e.key === 'I') {
                    e.preventDefault();
                    self.exec('italic');
                    return;
                }
                if (e.key === 'u' || e.key === 'U') {
                    e.preventDefault();
                    self.exec('underline');
                    return;
                }
            }

            // Backspace w checkliście (gdy pusta, usuwa checkboks i zamienia w zwykły akapit)
            if (e.key === 'Backspace') {
                var selB = window.getSelection();
                if (selB && selB.anchorNode) {
                    var checkItemB = self.closest(selB.anchorNode, '.notes-checklist-item');
                    if (checkItemB) {
                        var textSpanB = checkItemB.querySelector('span');
                        if (textSpanB && (textSpanB.innerText.trim() === '' || textSpanB.innerText === '\u00A0')) {
                            e.preventDefault();
                            var p = document.createElement('p');
                            p.innerHTML = '<br>';
                            checkItemB.parentNode.replaceChild(p, checkItemB);
                            var rangeB = document.createRange();
                            rangeB.selectNodeContents(p);
                            rangeB.collapse(false);
                            selB.removeAllRanges();
                            selB.addRange(rangeB);
                            self.savedRange = rangeB.cloneRange();
                            if (self.currentDotNetHelper) {
                                self.notifyContentChanged();
                            }
                            return;
                        }
                    }

                    // Backspace w pustym punkcie listy (ul > li, ol > li)
                    var liNodeB = self.closest(selB.anchorNode, 'li');
                    if (liNodeB && !self.closest(selB.anchorNode, '.notes-checklist-item')) {
                        var liTextB = (liNodeB.innerText || '').replace(/[\u200B-\u200D\uFEFF]/g, '').trim();
                        if (liTextB === '' || liTextB === '\u00A0') {
                            e.preventDefault();
                            var listParentB = liNodeB.parentNode;
                            var prevLi = liNodeB.previousElementSibling;
                            liNodeB.remove();

                            if (prevLi) {
                                var rPrev = document.createRange();
                                rPrev.selectNodeContents(prevLi);
                                rPrev.collapse(false);
                                selB.removeAllRanges();
                                selB.addRange(rPrev);
                                self.savedRange = rPrev.cloneRange();
                            } else {
                                var cleanP = document.createElement('p');
                                cleanP.innerHTML = '<br>';
                                if (listParentB && listParentB.children.length === 0) {
                                    if (listParentB.parentNode) {
                                        listParentB.parentNode.replaceChild(cleanP, listParentB);
                                    }
                                } else if (listParentB && listParentB.parentNode) {
                                    listParentB.parentNode.insertBefore(cleanP, listParentB);
                                }
                                var rP = document.createRange();
                                rP.selectNodeContents(cleanP);
                                rP.collapse(true);
                                selB.removeAllRanges();
                                selB.addRange(rP);
                                self.savedRange = rP.cloneRange();
                            }
                            self.notifyContentChanged();
                            return;
                        }
                    }
                }
            }

            // Enter w checkliście (tworzy kolejny punkt lub zamyka listę przy podwójnym Enter)
            if (e.key === 'Enter' && !e.shiftKey) {
                var selE = window.getSelection();
                if (selE && selE.anchorNode) {
                    var checkItem = self.closest(selE.anchorNode, '.notes-checklist-item');
                    if (checkItem) {
                        e.preventDefault();
                        var textSpan = checkItem.querySelector('span');
                        // Jeśli punkt pusty - zamień w zwykły paragraf i zakończ listę
                        if (textSpan && (textSpan.innerText.trim() === '' || textSpan.innerText === '\u00A0')) {
                            var p = document.createElement('p');
                            p.innerHTML = '<br>';
                            checkItem.parentNode.replaceChild(p, checkItem);
                            var rangeP = document.createRange();
                            rangeP.selectNodeContents(p);
                            rangeP.collapse(false);
                            selE.removeAllRanges();
                            selE.addRange(rangeP);
                            self.savedRange = rangeP.cloneRange();
                            if (self.currentDotNetHelper) {
                                self.notifyContentChanged();
                            }
                            return;
                        }

                        // Utwórz nowy punkt checklisty poniżej
                        var newItem = document.createElement('div');
                        newItem.className = 'notes-checklist-item';
                        newItem.innerHTML = '<input type="checkbox"><span>&nbsp;</span>';

                        if (checkItem.nextSibling) {
                            checkItem.parentNode.insertBefore(newItem, checkItem.nextSibling);
                        } else {
                            checkItem.parentNode.appendChild(newItem);
                        }

                        // Ustaw kursor w nowo utworzonym punkcie
                        var span = newItem.querySelector('span');
                        var rangeNew = document.createRange();
                        rangeNew.selectNodeContents(span);
                        rangeNew.collapse(false);
                        selE.removeAllRanges();
                        selE.addRange(rangeNew);
                        self.savedRange = rangeNew.cloneRange();

                        if (self.currentDotNetHelper) {
                            self.notifyContentChanged();
                        }
                        return;
                    }

                    // Enter w elementach listy punktowanej lub numerowanej (ul > li, ol > li)
                    var liNode = self.closest(selE.anchorNode, 'li');
                    if (liNode && !self.closest(selE.anchorNode, '.notes-checklist-item')) {
                        var liText = (liNode.innerText || '').replace(/[\u200B-\u200D\uFEFF]/g, '').trim();
                        // Jeśli punkt jest pusty -> natychmiastowe, czyste wyjście z trybu listy do normalnego akapitu
                        if (liText === '' || liText === '\u00A0') {
                            e.preventDefault();
                            var listParent = liNode.parentNode;
                            var cleanP = document.createElement('p');
                            cleanP.innerHTML = '<br>';

                            if (!listParent || listParent.children.length <= 1) {
                                if (listParent && listParent.parentNode) {
                                    listParent.parentNode.replaceChild(cleanP, listParent);
                                } else {
                                    editorEl.appendChild(cleanP);
                                }
                            } else {
                                var nextSiblings = [];
                                var next = liNode.nextSibling;
                                while (next) {
                                    nextSiblings.push(next);
                                    next = next.nextSibling;
                                }
                                liNode.remove();

                                if (listParent.nextSibling) {
                                    listParent.parentNode.insertBefore(cleanP, listParent.nextSibling);
                                } else {
                                    listParent.parentNode.appendChild(cleanP);
                                }

                                if (nextSiblings.length > 0) {
                                    var remainingList = document.createElement(listParent.tagName);
                                    for (var s = 0; s < nextSiblings.length; s++) {
                                        remainingList.appendChild(nextSiblings[s]);
                                    }
                                    if (cleanP.nextSibling) {
                                        cleanP.parentNode.insertBefore(remainingList, cleanP.nextSibling);
                                    } else {
                                        cleanP.parentNode.appendChild(remainingList);
                                    }
                                }
                            }

                            var rangeOut = document.createRange();
                            rangeOut.selectNodeContents(cleanP);
                            rangeOut.collapse(true);
                            selE.removeAllRanges();
                            selE.addRange(rangeOut);
                            self.savedRange = rangeOut.cloneRange();
                            self.notifyContentChanged();
                            return;
                        }
                    }
                }
            }
        };

        // Nasłuchiwanie kliknięć w checkboxy, wstawione obrazy (lightbox) oraz przyciski w kartach kodu
        function handleEditorClick(e) {
            var target = e.target;
            if (!target) return;

            var copyBtn = target.classList && target.classList.contains('code-copy-btn') ? target : (target.closest ? target.closest('.code-copy-btn') : null);
            if (copyBtn) {
                e.preventDefault();
                e.stopPropagation();
                self.copyCode(copyBtn);
                return;
            }

            var formatBtn = target.classList && target.classList.contains('code-format-btn') ? target : (target.closest ? target.closest('.code-format-btn') : null);
            if (formatBtn) {
                e.preventDefault();
                e.stopPropagation();
                self.highlightBlock(formatBtn);
                return;
            }

            if (target.type === 'checkbox') {
                self.onChecklistToggle(target);
                return;
            }

            var img = target.tagName === 'IMG' ? target : (target.closest ? target.closest('img') : null);
            if (img && (img === editorEl || editorEl.contains(img))) {
                e.preventDefault();
                e.stopPropagation();
                if (self.currentDotNetHelper) {
                    var attId = img.getAttribute('data-attachment-id') || '';
                    var src = img.getAttribute('src') || '';
                    self.currentDotNetHelper.invokeMethodAsync('OnInlineImageClicked', attId, src);
                }
            }
        }

        editorEl.addEventListener('click', handleEditorClick);
        editorEl.addEventListener('dblclick', handleEditorClick);

        editorEl.addEventListener('change', function (e) {
            var target = e.target;
            if (!target) return;
            var langSelect = target.classList && target.classList.contains('code-lang-select') ? target : (target.closest ? target.closest('.code-lang-select') : null);
            if (langSelect) {
                e.stopPropagation();
                self.onCodeLangSelect(langSelect);
            }
        });

        // Obsługa dotyku na urządzeniach mobilnych (iOS / iPadOS) wewnątrz contenteditable
        var touchStartX = 0, touchStartY = 0, touchStartTime = 0;
        editorEl.addEventListener('touchstart', function (e) {
            if (e.touches && e.touches.length === 1) {
                touchStartX = e.touches[0].clientX;
                touchStartY = e.touches[0].clientY;
                touchStartTime = Date.now();
            }
        }, { passive: true });

        editorEl.addEventListener('touchend', function (e) {
            self.saveSelection();
            if (e.changedTouches && e.changedTouches.length === 1) {
                var dx = Math.abs(e.changedTouches[0].clientX - touchStartX);
                var dy = Math.abs(e.changedTouches[0].clientY - touchStartY);
                var dt = Date.now() - touchStartTime;
                if (dx < 14 && dy < 14 && dt < 450) {
                    var target = document.elementFromPoint(e.changedTouches[0].clientX, e.changedTouches[0].clientY);
                    var img = target && (target.tagName === 'IMG' ? target : (target.closest ? target.closest('img') : null));
                    if (img && editorEl.contains(img)) {
                        e.preventDefault();
                        if (self.currentDotNetHelper) {
                            var attId = img.getAttribute('data-attachment-id') || '';
                            var src = img.getAttribute('src') || '';
                            self.currentDotNetHelper.invokeMethodAsync('OnInlineImageClicked', attId, src);
                        }
                    }
                }
            }
        });

        // Globalny przechwytywacz kliknięć w fazie capturing dla obrazów w edytorze
        if (!window.__notesGlobalImageListenerAttached) {
            window.__notesGlobalImageListenerAttached = true;
            document.addEventListener('click', function (e) {
                var target = e.target;
                if (!target) return;
                var editor = self.closest(target, '.notes-rich-editor');
                if (!editor) return;

                var img = target.tagName === 'IMG' ? target : (target.closest ? target.closest('img') : null);
                if (img && editor.contains(img)) {
                    e.preventDefault();
                    e.stopPropagation();
                    if (self.currentDotNetHelper) {
                        var attId = img.getAttribute('data-attachment-id') || '';
                        var src = img.getAttribute('src') || '';
                        self.currentDotNetHelper.invokeMethodAsync('OnInlineImageClicked', attId, src);
                    }
                }
            }, true);
        }

        // Pokoloruj składnię istniejących bloków kodu po zainicjowaniu
        setTimeout(function () {
            self.highlightAllCodeBlocks();
        }, 150);
    },

    /**
     * Sanitizes untrusted HTML using a strict whitelist of tags and attributes.
     */
    sanitizeHtml: function (dirtyHtml) {
        if (!dirtyHtml) return '';
        try {
            var ALLOWED_TAGS = {
                P: true, BR: true, H1: true, H2: true, B: true, STRONG: true,
                I: true, EM: true, U: true, S: true, STRIKE: true, UL: true,
                OL: true, LI: true, BLOCKQUOTE: true, DIV: true, SPAN: true,
                MARK: true, PRE: true, CODE: true, INPUT: true, SELECT: true,
                OPTION: true, BUTTON: true, IMG: true
            };
            var DROP_ENTIRELY_TAGS = {
                STYLE: true, SVG: true, MATH: true, TEMPLATE: true, SCRIPT: true,
                IFRAME: true, OBJECT: true, EMBED: true, FORM: true, META: true,
                BASE: true, LINK: true, NOSCRIPT: true, TITLE: true, TEXTAREA: true,
                AUDIO: true, VIDEO: true, SOURCE: true, CANVAS: true, APPLET: true
            };
            var ALLOWED_ATTRS = {
                'class': true,
                'data-attachment-id': true,
                'data-lang': true,
                'data-placeholder': true,
                'data-eol': true,
                'contenteditable': true,
                'spellcheck': true,
                'type': true,
                'checked': true,
                'value': true,
                'selected': true,
                'title': true,
                'aria-label': true,
                'alt': true,
                'src': true
            };
            var SAFE_DATA_IMAGE_REGEX = /^data:image\/(jpeg|png|webp|gif);base64,[A-Za-z0-9+/=\s]+$/i;
            var SAFE_ATT_ID_REGEX = /^[a-zA-Z0-9_-]{1,80}$/;

            function sanitizeNode(node) {
                var children = Array.from(node.childNodes || []);
                for (var i = 0; i < children.length; i++) {
                    var child = children[i];
                    if (child.nodeType === 8) { // Comment node
                        node.removeChild(child);
                        continue;
                    }
                    if (child.nodeType !== 1) {
                        continue;
                    }

                    var tag = (child.tagName || '').toUpperCase();
                    if (DROP_ENTIRELY_TAGS[tag]) {
                        node.removeChild(child);
                        continue;
                    }

                    sanitizeNode(child);

                    if (!ALLOWED_TAGS[tag]) {
                        // Unwrap unlisted safe container tags while preserving sanitized inner nodes
                        while (child.firstChild) {
                            node.insertBefore(child.firstChild, child);
                        }
                        node.removeChild(child);
                        continue;
                    }

                    if (tag === 'INPUT') {
                        var inputType = (child.getAttribute('type') || '').trim().toLowerCase();
                        if (inputType !== 'checkbox') {
                            node.removeChild(child);
                            continue;
                        }
                    }

                    var attrs = Array.from(child.attributes || []);
                    for (var a = 0; a < attrs.length; a++) {
                        var attrName = attrs[a].name.toLowerCase();
                        var attrVal = attrs[a].value || '';

                        if (!ALLOWED_ATTRS[attrName]) {
                            child.removeAttribute(attrs[a].name);
                            continue;
                        }

                        if (attrName === 'src') {
                            var cleanSrc = attrVal.replace(/[\x00-\x1F\x7F]/g, '').trim();
                            if (tag !== 'IMG' || !SAFE_DATA_IMAGE_REGEX.test(cleanSrc)) {
                                child.removeAttribute(attrs[a].name);
                            } else {
                                child.setAttribute('src', cleanSrc);
                            }
                            continue;
                        }

                        if (attrName === 'data-attachment-id') {
                            if (!SAFE_ATT_ID_REGEX.test(attrVal.trim())) {
                                child.removeAttribute(attrs[a].name);
                            }
                            continue;
                        }

                        if (attrName === 'type') {
                            if (tag === 'INPUT') {
                                child.setAttribute('type', 'checkbox');
                            } else if (tag === 'BUTTON') {
                                child.setAttribute('type', 'button');
                            } else {
                                child.removeAttribute(attrs[a].name);
                            }
                        }
                    }
                }
            }

            var parser = new DOMParser();
            var doc = parser.parseFromString(dirtyHtml, 'text/html');
            sanitizeNode(doc.body);
            return doc.body.innerHTML;
        } catch (e) {
            return '';
        }
    },

    /**
     * Sets HTML content and re-triggers code syntax formatting.
     */
    setContent: function (editorEl, html, noteId) {
        if (!editorEl) return;
        if (this.editorEl && this.currentNoteId && this.currentNoteId !== noteId && this.hasDirtyChanges) {
            this.flush().catch(function () {});
        }
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
        clearTimeout(this._codeHighlightTimer);
        this._codeHighlightTimer = null;
        this._isComposing = false;
        this.editorEl = editorEl;
        if (noteId !== undefined && noteId !== null) {
            this.currentNoteId = noteId;
        } else {
            this.currentNoteId = null;
        }
        this.hasDirtyChanges = false;
        const safeHtml = this.sanitizeHtml(html || '');
        if (editorEl.innerHTML !== safeHtml) {
            editorEl.innerHTML = safeHtml;
            this.highlightAllCodeBlocks();
        }
    },

    /**
     * Executes standard contentEditable command.
     */
    exec: function (command, value) {
        document.execCommand(command, false, value || null);
        this.updateToolbarStates();
        this.notifyContentChanged();
    },

    /**
     * Sets current block format to heading tag (H1, H2, P).
     */
    setHeading: function (tag) {
        document.execCommand('formatBlock', false, tag);
        this.updateToolbarStates();
        this.notifyContentChanged();
    },

    /**
     * Toggles text background highlight color (highlighter marker).
     */
    toggleHighlightColor: function () {
        var selection = window.getSelection();
        if (!selection || selection.rangeCount === 0) return;

        var range = selection.getRangeAt(0);
        var parentMark = this.closest(range.commonAncestorContainer, 'mark.notes-highlighter');

        if (parentMark) {
            // Usunięcie zakreślenia
            var text = document.createTextNode(parentMark.innerText);
            parentMark.parentNode.replaceChild(text, parentMark);
        } else {
            // Dodanie zakreślenia
            if (!range.collapsed) {
                var mark = document.createElement('mark');
                mark.className = 'notes-highlighter';
                mark.appendChild(range.extractContents());
                range.insertNode(mark);
            } else {
                document.execCommand('hiliteColor', false, '#fef08a');
            }
        }
        this.notifyContentChanged();
    },

    /**
     * Inserts an inline image with data-attachment-id token.
     * Uses robust DOM element creation and saved selection ranges
     * to avoid focus loss or silent failures of deprecated document.execCommand.
     */
    insertInlineImage: function (attachmentId, dataUri, altText) {
        if (!this.editorEl || !this.editorEl.isConnected) {
            this.editorEl = document.querySelector('.notes-rich-editor');
        }
        if (!this.editorEl) return false;

        try {
            this.editorEl.focus();
        } catch (e) {}

        var alt = altText || 'Zdjęcie tablicy';
        var p = document.createElement('p');
        var img = document.createElement('img');
        img.setAttribute('data-attachment-id', attachmentId);
        img.setAttribute('src', dataUri);
        img.className = 'note-inline-image';
        img.alt = alt;
        p.appendChild(img);

        var pSpacing = document.createElement('p');
        pSpacing.innerHTML = '<br>';

        var sel = window.getSelection();
        var rangeToUse = null;

        if (this.savedRange &&
            this.savedRange.commonAncestorContainer &&
            this.editorEl.contains(this.savedRange.commonAncestorContainer)) {
            rangeToUse = this.savedRange;
        } else if (sel &&
                   sel.rangeCount > 0 &&
                   sel.getRangeAt(0).commonAncestorContainer &&
                   this.editorEl.contains(sel.getRangeAt(0).commonAncestorContainer)) {
            rangeToUse = sel.getRangeAt(0);
        }

        var insertedViaRange = false;
        if (rangeToUse) {
            try {
                rangeToUse.deleteContents();
                rangeToUse.insertNode(pSpacing);
                rangeToUse.insertNode(p);
                insertedViaRange = true;
            } catch (e) {
                insertedViaRange = false;
            }
        }

        if (!insertedViaRange) {
            this.editorEl.appendChild(p);
            this.editorEl.appendChild(pSpacing);
        }

        try {
            var newRange = document.createRange();
            newRange.selectNodeContents(pSpacing);
            newRange.collapse(false);
            if (sel) {
                sel.removeAllRanges();
                sel.addRange(newRange);
            }
            this.savedRange = newRange.cloneRange();
        } catch (e) {}

        try {
            img.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        } catch (e) {}

        this.notifyContentChanged();
        return true;
    },

    /**
     * Inserts a new interactive checklist item.
     */
    insertChecklist: function () {
        var html = '<div class="notes-checklist-item"><input type="checkbox"><span>Nowe zadanie...</span></div><p><br></p>';
        document.execCommand('insertHTML', false, html);
        this.notifyContentChanged();
    },

    scheduleSave: function () {
        var self = this;
        this.hasDirtyChanges = true;
        clearTimeout(this.debounceTimer);
        this.debounceTimer = setTimeout(function () {
            self.notifyContentChanged();
        }, 500);
    },

    getActiveCodeElement: function () {
        if (!this.editorEl) return null;
        var sel = window.getSelection();
        if (!sel || !sel.anchorNode) return null;
        var codeEl = this.closest(sel.anchorNode, 'code');
        if (!codeEl || !this.editorEl.contains(codeEl)) return null;
        if (!this.closest(codeEl, '.notes-code-card, .code-block-wrapper')) return null;
        return codeEl;
    },

    escapeHtml: function (str) {
        return (str || '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');
    },

    getCodePlainText: function (codeEl) {
        if (!codeEl) return '';
        var out = '';
        function walk(node) {
            if (!node) return;
            if (node.nodeType === 3) {
                out += (node.nodeValue || '').replace(/\u00A0/g, ' ');
                return;
            }
            if (node.nodeType !== 1) return;
            var tag = (node.tagName || '').toUpperCase();
            if (tag === 'BR') {
                if (node.getAttribute('data-eol') !== '1') {
                    out += '\n';
                }
                return;
            }
            var children = node.childNodes;
            for (var i = 0; i < children.length; i++) {
                walk(children[i]);
            }
            if ((tag === 'DIV' || tag === 'P') && node !== codeEl && node.nextSibling) {
                out += '\n';
            }
        }
        walk(codeEl);
        return out.replace(/\r\n?/g, '\n');
    },

    _countCharsInNode: function (node) {
        if (!node) return 0;
        if (node.nodeType === 3) return (node.nodeValue || '').length;
        if (node.nodeType !== 1) return 0;
        var tag = (node.tagName || '').toUpperCase();
        if (tag === 'BR') return node.getAttribute('data-eol') === '1' ? 0 : 1;
        var sum = 0;
        for (var i = 0; i < node.childNodes.length; i++) {
            sum += this._countCharsInNode(node.childNodes[i]);
        }
        if ((tag === 'DIV' || tag === 'P') && node.nextSibling) sum += 1;
        return sum;
    },

    _offsetToBoundary: function (codeEl, container, offset) {
        if (!codeEl || !container || !codeEl.contains(container)) return null;
        if (container === codeEl) {
            var total = 0;
            var limit = Math.min(offset, codeEl.childNodes.length);
            for (var i = 0; i < limit; i++) {
                total += this._countCharsInNode(codeEl.childNodes[i]);
            }
            return total;
        }

        var count = 0;
        var found = false;
        var self = this;

        function walk(node) {
            if (found || !node) return;
            if (node === container) {
                if (node.nodeType === 3) {
                    count += Math.min(offset, (node.nodeValue || '').length);
                } else {
                    var lim = Math.min(offset, node.childNodes.length);
                    for (var c = 0; c < lim; c++) {
                        count += self._countCharsInNode(node.childNodes[c]);
                    }
                }
                found = true;
                return;
            }
            if (node.nodeType === 3) {
                count += (node.nodeValue || '').length;
                return;
            }
            if (node.nodeType !== 1) return;
            var tag = (node.tagName || '').toUpperCase();
            if (tag === 'BR') {
                if (node.getAttribute('data-eol') !== '1') count += 1;
                return;
            }
            for (var i = 0; i < node.childNodes.length; i++) {
                walk(node.childNodes[i]);
                if (found) return;
            }
            if ((tag === 'DIV' || tag === 'P') && node !== codeEl && node.nextSibling) {
                count += 1;
            }
        }

        walk(codeEl);
        return found ? count : null;
    },

    getCaretCharacterOffsetWithin: function (codeEl) {
        var sel = window.getSelection();
        if (!sel || sel.rangeCount === 0) return null;
        var range = sel.getRangeAt(0);
        return this._offsetToBoundary(codeEl, range.endContainer, range.endOffset);
    },

    getCaretSelectionOffsetsWithin: function (codeEl) {
        var sel = window.getSelection();
        if (!sel || sel.rangeCount === 0) return null;
        var range = sel.getRangeAt(0);
        var start = this._offsetToBoundary(codeEl, range.startContainer, range.startOffset);
        var end = this._offsetToBoundary(codeEl, range.endContainer, range.endOffset);
        if (start === null || end === null) return null;
        return start <= end ? { start: start, end: end } : { start: end, end: start };
    },

    setCaretCharacterOffsetWithin: function (codeEl, targetOffset) {
        if (!codeEl) return;
        var sel = window.getSelection();
        if (!sel) return;

        var offset = Math.max(0, targetOffset || 0);
        var current = 0;
        var placed = false;

        var walker = document.createTreeWalker(codeEl, NodeFilter.SHOW_TEXT, null, false);
        var textNode = walker.nextNode();
        while (textNode) {
            var len = (textNode.nodeValue || '').length;
            if (offset <= current + len) {
                var r = document.createRange();
                r.setStart(textNode, offset - current);
                r.collapse(true);
                sel.removeAllRanges();
                sel.addRange(r);
                this.savedRange = r.cloneRange();
                placed = true;
                break;
            }
            current += len;
            textNode = walker.nextNode();
        }

        if (!placed) {
            var rFallback = document.createRange();
            var eolBr = codeEl.querySelector('br[data-eol="1"]');
            if (eolBr && eolBr.parentNode === codeEl) {
                rFallback.setStartBefore(eolBr);
            } else {
                rFallback.selectNodeContents(codeEl);
            }
            rFallback.collapse(false);
            sel.removeAllRanges();
            sel.addRange(rFallback);
            this.savedRange = rFallback.cloneRange();
        }
    },

    insertPlainTextInCode: function (codeEl, textToInsert) {
        if (!codeEl) return;
        var card = this.closest(codeEl, '.notes-code-card, .code-block-wrapper');
        var lang = card ? (card.getAttribute('data-lang') || 'C#') : 'C#';
        var fullText = this.getCodePlainText(codeEl);
        var bounds = this.getCaretSelectionOffsetsWithin(codeEl);
        var start = bounds ? bounds.start : fullText.length;
        var end = bounds ? bounds.end : fullText.length;

        var cleanInsert = (textToInsert || '').replace(/\r\n?/g, '\n');
        var nextText = fullText.slice(0, start) + cleanInsert + fullText.slice(end);
        var nextCaret = start + cleanInsert.length;

        this.highlightCodeFromText(codeEl, nextText, lang);
        this.setCaretCharacterOffsetWithin(codeEl, nextCaret);
        this.hasDirtyChanges = true;
    },

    rehighlightCodePreservingCaret: function (codeEl) {
        if (!codeEl) return;
        var card = this.closest(codeEl, '.notes-code-card, .code-block-wrapper');
        var lang = card ? (card.getAttribute('data-lang') || 'C#') : 'C#';
        var offset = this.getCaretCharacterOffsetWithin(codeEl);
        this.highlightCodeElement(codeEl, lang);
        if (offset !== null) {
            this.setCaretCharacterOffsetWithin(codeEl, offset);
        }
    },

    ensureTrailingParagraph: function (card) {
        if (!card || !card.parentNode) return null;
        var next = card.nextElementSibling;
        if (next) {
            return next;
        }
        var p = document.createElement('p');
        p.innerHTML = '<br>';
        if (card.nextSibling) {
            card.parentNode.insertBefore(p, card.nextSibling);
        } else {
            card.parentNode.appendChild(p);
        }
        return p;
    },

    moveCaretOutsideCodeBlock: function (card) {
        if (!card) return;
        var p = this.ensureTrailingParagraph(card);
        if (!p) return;
        if (this.editorEl) {
            try { this.editorEl.focus(); } catch (e) {}
        }
        var sel = window.getSelection();
        if (sel) {
            var r = document.createRange();
            r.selectNodeContents(p);
            r.collapse(true);
            sel.removeAllRanges();
            sel.addRange(r);
            this.savedRange = r.cloneRange();
        }
    },

    _buildLangSelect: function (selectedLang) {
        var normalized = this.normalizeCodeLang(selectedLang);
        var select = document.createElement('select');
        select.className = 'code-lang-select';
        select.setAttribute('contenteditable', 'false');
        select.setAttribute('aria-label', 'Język programowania');
        for (var i = 0; i < this.CODE_LANGUAGES.length; i++) {
            var opt = document.createElement('option');
            opt.value = this.CODE_LANGUAGES[i].value;
            opt.textContent = this.CODE_LANGUAGES[i].label;
            if (opt.value === normalized) {
                opt.selected = true;
            }
            select.appendChild(opt);
        }
        return select;
    },

    _createCodeCardElement: function (lang) {
        var normalized = this.normalizeCodeLang(lang);

        var card = document.createElement('div');
        card.className = 'notes-code-card code-block-wrapper';
        card.setAttribute('contenteditable', 'false');
        card.setAttribute('data-lang', normalized);

        var header = document.createElement('div');
        header.className = 'notes-code-header code-block-header';
        header.setAttribute('contenteditable', 'false');

        var left = document.createElement('div');
        left.className = 'code-header-left';
        left.setAttribute('contenteditable', 'false');
        left.appendChild(this._buildLangSelect(normalized));

        var actions = document.createElement('div');
        actions.className = 'code-header-actions';
        actions.setAttribute('contenteditable', 'false');

        var formatBtn = document.createElement('button');
        formatBtn.type = 'button';
        formatBtn.className = 'code-format-btn';
        formatBtn.setAttribute('contenteditable', 'false');
        formatBtn.setAttribute('title', 'Zatwierdź i wyjdź z bloku kodu');
        formatBtn.setAttribute('aria-label', 'Zatwierdź i koloruj kod');

        var copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.className = 'code-copy-btn';
        copyBtn.setAttribute('contenteditable', 'false');
        copyBtn.setAttribute('title', 'Kopiuj kod');
        copyBtn.setAttribute('aria-label', 'Kopiuj kod');

        actions.appendChild(formatBtn);
        actions.appendChild(copyBtn);

        header.appendChild(left);
        header.appendChild(actions);

        var pre = document.createElement('pre');
        pre.setAttribute('contenteditable', 'false');

        var code = document.createElement('code');
        code.setAttribute('contenteditable', 'true');
        code.setAttribute('spellcheck', 'false');
        code.setAttribute('data-placeholder', '// Wpisz lub wklej kod...');

        pre.appendChild(code);
        card.appendChild(header);
        card.appendChild(pre);
        return card;
    },

    /**
     * Inserts an interactive code card block at a valid selection inside the editor
     * (or appends at the end), guarantees a trailing <p><br></p>, and places focus in <code>.
     */
    insertCodeBlock: function (language) {
        if (!this.editorEl || !this.editorEl.isConnected) {
            this.editorEl = document.querySelector('.notes-rich-editor, .note-editor');
        }
        if (!this.editorEl) return false;

        try {
            this.editorEl.focus();
        } catch (e) {}

        var sel = window.getSelection();
        var activeRange = null;

        if (sel && sel.rangeCount > 0 && sel.getRangeAt(0).commonAncestorContainer && this.editorEl.contains(sel.getRangeAt(0).commonAncestorContainer)) {
            activeRange = sel.getRangeAt(0);
        } else if (this.savedRange && this.savedRange.commonAncestorContainer && this.editorEl.contains(this.savedRange.commonAncestorContainer)) {
            activeRange = this.savedRange;
        } else {
            activeRange = document.createRange();
            activeRange.selectNodeContents(this.editorEl);
            activeRange.collapse(false);
            if (sel) {
                sel.removeAllRanges();
                sel.addRange(activeRange);
            }
        }

        var card = this._createCodeCardElement(language || 'C#');
        var pSpacing = document.createElement('p');
        pSpacing.innerHTML = '<br>';

        var existingCard = this.closest(activeRange.commonAncestorContainer, '.notes-code-card, .code-block-wrapper');
        if (existingCard && existingCard.parentNode) {
            existingCard.parentNode.insertBefore(card, existingCard.nextSibling);
            card.parentNode.insertBefore(pSpacing, card.nextSibling);
        } else {
            // Znajdź najwyższy blok bezpośrednio w edytorze, aby nie zagnieżdżać bloku kodu w <p>
            var topChild = activeRange.startContainer;
            while (topChild && topChild.parentNode && topChild.parentNode !== this.editorEl) {
                topChild = topChild.parentNode;
            }

            if (topChild && topChild.parentNode === this.editorEl) {
                var isEmptyPara = topChild.nodeType === 1 &&
                    (topChild.tagName === 'P' || topChild.tagName === 'DIV') &&
                    (topChild.innerText || '').trim() === '' &&
                    !topChild.querySelector('img, input, .notes-code-card, .code-block-wrapper');
                if (isEmptyPara) {
                    this.editorEl.replaceChild(card, topChild);
                    if (card.nextSibling) {
                        this.editorEl.insertBefore(pSpacing, card.nextSibling);
                    } else {
                        this.editorEl.appendChild(pSpacing);
                    }
                } else if (topChild.nextSibling) {
                    this.editorEl.insertBefore(card, topChild.nextSibling);
                    this.editorEl.insertBefore(pSpacing, card.nextSibling);
                } else {
                    this.editorEl.appendChild(card);
                    this.editorEl.appendChild(pSpacing);
                }
            } else {
                this.editorEl.appendChild(card);
                this.editorEl.appendChild(pSpacing);
            }
        }

        var codeEl = card.querySelector('code');
        if (codeEl) {
            try { codeEl.focus(); } catch (e) {}
            this.setCaretCharacterOffsetWithin(codeEl, 0);
        }

        try {
            card.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        } catch (e) {}

        this.notifyContentChanged();
        return true;
    },

    onCodeLangSelect: function (selectEl) {
        if (!selectEl) return;
        var card = this.closest(selectEl, '.notes-code-card, .code-block-wrapper');
        if (!card) return;
        var lang = this.normalizeCodeLang(selectEl.value);
        card.setAttribute('data-lang', lang);
        var codeEl = card.querySelector('code');
        if (codeEl) {
            this.highlightCodeElement(codeEl, lang);
        }
        this.notifyContentChanged();
    },

    onCodeBlur: function (codeEl) {
        if (!codeEl) return;
        var card = this.closest(codeEl, '.notes-code-card, .code-block-wrapper');
        var lang = card ? (card.getAttribute('data-lang') || 'C#') : 'C#';
        this.highlightCodeElement(codeEl, lang);
        this.notifyContentChanged();
    },

    highlightBlock: function (buttonEl) {
        if (!buttonEl) return;
        var card = this.closest(buttonEl, '.notes-code-card, .code-block-wrapper');
        if (!card) return;
        var codeEl = card.querySelector('code');
        var lang = card.getAttribute('data-lang') || 'C#';
        if (codeEl) {
            this.highlightCodeElement(codeEl, lang);
        }
        buttonEl.classList.add('is-done');
        setTimeout(function () {
            buttonEl.classList.remove('is-done');
        }, 1400);
        this.moveCaretOutsideCodeBlock(card);
        this.notifyContentChanged();
    },

    highlightAllCodeBlocks: function () {
        if (!this.editorEl) return;
        var cards = this.editorEl.querySelectorAll('.notes-code-card, .code-block-wrapper');
        for (var i = 0; i < cards.length; i++) {
            var card = cards[i];
            if (!card.classList.contains('notes-code-card')) card.classList.add('notes-code-card');
            if (!card.classList.contains('code-block-wrapper')) card.classList.add('code-block-wrapper');

            var header = card.querySelector('.notes-code-header, .code-block-header');
            if (header) {
                if (!header.classList.contains('notes-code-header')) header.classList.add('notes-code-header');
                if (!header.classList.contains('code-block-header')) header.classList.add('code-block-header');
            }

            var rawLang = card.getAttribute('data-lang') || 'C#';
            var lang = this.normalizeCodeLang(rawLang);
            card.setAttribute('data-lang', lang);

            var selectEl = card.querySelector('.code-lang-select');
            if (selectEl) {
                var newSelect = this._buildLangSelect(lang);
                selectEl.parentNode.replaceChild(newSelect, selectEl);
            }

            var fmtBtn = card.querySelector('.code-format-btn');
            if (fmtBtn) {
                fmtBtn.textContent = '';
                fmtBtn.setAttribute('title', 'Zatwierdź i wyjdź z bloku kodu');
                fmtBtn.setAttribute('aria-label', 'Zatwierdź i koloruj kod');
            }

            var copyBtn = card.querySelector('.code-copy-btn');
            if (copyBtn) {
                copyBtn.textContent = '';
                copyBtn.setAttribute('title', 'Kopiuj kod');
                copyBtn.setAttribute('aria-label', 'Kopiuj kod');
            }

            var codeEl = card.querySelector('code');
            if (codeEl) {
                if (!codeEl.getAttribute('data-placeholder')) {
                    codeEl.setAttribute('data-placeholder', '// Wpisz lub wklej kod...');
                }
                this.highlightCodeElement(codeEl, lang);
            }

            this.ensureTrailingParagraph(card);
        }
    },

    _LANG_SPECS: {
        'C#': {
            regex: /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(\B#[ \t]*(?:if|elif|else|endif|region|endregion|define|undef|pragma|nullable)[^\n]*)|(\$@"(?:""|[^"])*"|@"(?:""|[^"])*"|\$"(?:\\.|[^"\\])*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|\b(0x[0-9a-fA-F_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[fFdDmMuUlL]+)?)\b|(\b[A-Za-z_]\w*\b)/g,
            keywords: /^(?:abstract|as|base|bool|break|byte|case|catch|char|checked|class|const|continue|decimal|default|delegate|do|double|else|enum|event|explicit|extern|false|finally|fixed|float|for|foreach|goto|if|implicit|in|int|interface|internal|is|lock|long|namespace|new|null|object|operator|out|override|params|private|protected|public|readonly|record|ref|return|sbyte|sealed|short|sizeof|stackalloc|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unsafe|ushort|using|var|virtual|void|volatile|while|async|await|get|set|init|value|yield|where|select|from|partial|required|nameof|global|extends|implements|super|final|throws|package|import)$/,
            types: /^(?:String|Int32|Int64|Boolean|Double|Decimal|DateTime|TimeSpan|Task|ValueTask|List|Dictionary|HashSet|IEnumerable|IReadOnlyList|CancellationToken|Exception|Console|Math|Object|Action|Func|Span|JsonSerializer|Regex|StringBuilder|Integer|ArrayList|HashMap|System)$/
        },
        'C++': {
            regex: /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(^[ \t]*#[ \t]*[a-zA-Z_]\w*[^\n]*)|((?:u8|u|U|L)?"(?:\\.|[^"\\])*"|(?:u8|u|U|L)?'(?:\\.|[^'\\])*')|\b(0x[0-9a-fA-F']+|0b[01']+|\d[\d']*(?:\.\d[\d']*)?(?:[eE][+-]?\d+)?[uUlLfF]*)\b|(\b[A-Za-z_]\w*\b)/gm,
            keywords: /^(?:alignas|alignof|and|asm|auto|bool|break|case|catch|char|char8_t|char16_t|char32_t|class|const|consteval|constexpr|constinit|const_cast|continue|co_await|co_return|co_yield|decltype|default|delete|do|double|dynamic_cast|else|enum|explicit|export|extern|false|float|for|friend|goto|if|inline|int|long|mutable|namespace|new|noexcept|not|nullptr|operator|or|private|protected|public|register|reinterpret_cast|requires|return|short|signed|sizeof|static|static_assert|static_cast|struct|switch|template|this|throw|true|try|typedef|typeid|typename|union|unsigned|using|virtual|void|volatile|wchar_t|while|override|final)$/,
            types: /^(?:std|string|string_view|vector|map|unordered_map|set|unordered_set|array|pair|tuple|unique_ptr|shared_ptr|weak_ptr|size_t|ptrdiff_t|int8_t|int16_t|int32_t|int64_t|uint8_t|uint16_t|uint32_t|uint64_t|FILE|ostream|istream|cout|cin|endl)$/
        },
        'Python': {
            regex: /(#[^\n]*)|(@[A-Za-z_][\w.]*)|((?:[fFrRbBuU]{0,2})(?:"""[\s\S]*?"""|'''[\s\S]*?'''|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'))|\b(0x[0-9a-fA-F_]+|0b[01_]+|0o[0-7_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?j?)\b|(\b[A-Za-z_]\w*\b)/g,
            keywords: /^(?:and|as|assert|async|await|break|class|continue|def|del|elif|else|except|False|finally|for|from|global|if|import|in|is|lambda|match|case|None|nonlocal|not|or|pass|raise|return|True|try|while|with|yield|self|cls)$/,
            types: /^(?:int|float|str|bool|list|dict|set|tuple|bytes|bytearray|object|Exception|ValueError|TypeError|KeyError|Optional|List|Dict|Tuple|Any|Callable|Sequence)$/
        },
        'JavaScript': {
            regex: /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(@[A-Za-z_]\w*)|(`(?:\\.|[^`\\])*`|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|\b(0x[0-9a-fA-F_]+|0b[01_]+|0o[0-7_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?n?)\b|(\b[A-Za-z_$][\w$]*\b)/g,
            keywords: /^(?:async|await|break|case|catch|class|const|continue|debugger|default|delete|do|else|enum|export|extends|false|finally|for|from|function|get|if|implements|import|in|instanceof|interface|let|new|null|of|package|private|protected|public|readonly|return|set|static|super|switch|this|throw|true|try|type|typeof|undefined|var|void|while|with|yield|as|satisfies|keyof)$/,
            types: /^(?:string|number|boolean|any|unknown|never|object|symbol|bigint|Array|Promise|Record|Partial|Required|Readonly|Map|Set|WeakMap|WeakSet|Date|RegExp|Error|Math|JSON|Object|console|window|document)$/
        },
        'SQL': {
            regex: /(--[^\n]*|\/\*[\s\S]*?\*\/)|(\B:\w+|\B@\w+)|('(?:''|[^'])*'|"(?:\\.|[^"\\])*")|\b(\d+(?:\.\d+)?)\b|(\b[A-Za-z_]\w*\b)/g,
            keywords: /^(?:SELECT|DISTINCT|FROM|WHERE|INSERT|INTO|VALUES|UPDATE|SET|DELETE|CREATE|ALTER|DROP|TABLE|VIEW|INDEX|PRIMARY|KEY|FOREIGN|REFERENCES|CONSTRAINT|DEFAULT|CHECK|UNIQUE|NOT|NULL|AND|OR|IN|IS|LIKE|ILIKE|BETWEEN|EXISTS|CASE|WHEN|THEN|ELSE|END|AS|JOIN|INNER|LEFT|RIGHT|FULL|OUTER|CROSS|ON|GROUP|BY|HAVING|ORDER|ASC|DESC|LIMIT|OFFSET|FETCH|UNION|ALL|EXCEPT|INTERSECT|WITH|OVER|PARTITION|BEGIN|COMMIT|ROLLBACK|TRANSACTION|PRAGMA)$/i,
            types: /^(?:INT|INTEGER|BIGINT|SMALLINT|TINYINT|DECIMAL|NUMERIC|FLOAT|REAL|DOUBLE|BOOLEAN|BOOL|BIT|CHAR|VARCHAR|NVARCHAR|TEXT|NTEXT|DATE|TIME|DATETIME|TIMESTAMP|UUID|BLOB|JSON|JSONB|SERIAL|BIGSERIAL|COUNT|SUM|AVG|MIN|MAX|COALESCE|NOW)$/i
        },
        'HTML': {
            regex: /(<!--[\s\S]*?-->|\/\*[\s\S]*?\*\/)|(<!DOCTYPE\b[^>]*>|@[a-zA-Z-]+|--[a-zA-Z0-9-]+)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|(#[0-9a-fA-F]{3,8}\b|\b\d+(?:\.\d+)?(?:px|em|rem|%|vh|vw|dvh|fr|deg|s|ms)?\b)|(<\/?[A-Za-z][A-Za-z0-9:-]*|\/?>|\b[A-Za-z_][A-Za-z0-9_-]*\b)/g,
            keywords: /^(?:!important|html|head|body|div|span|section|article|header|footer|nav|main|aside|button|input|select|option|textarea|form|label|script|style|link|meta|img|svg|path|table|thead|tbody|tr|th|td|ul|ol|li|a|p|h1|h2|h3|h4|code|pre)$/i,
            types: /^(?:class|id|style|href|src|type|value|name|placeholder|title|aria-label|role|tabindex|contenteditable|color|background|background-color|display|position|flex|grid|padding|margin|border|border-radius|width|height|font-size|font-weight|z-index|opacity|transition|transform)$/i
        },
        'JSON': {
            regex: /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(\b(?:true|false|null)\b)|("(?:\\.|[^"\\])*")|(-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)|(\b[A-Za-z_]\w*\b)/g,
            keywords: /^(?:true|false|null)$/,
            types: null
        },
        'Bash': {
            regex: /(#[^\n]*)|(\$\{[^}]+\}|\$[A-Za-z_]\w*|\$[0-9@#?*!$])|("(?:\\.|[^"\\])*"|'[^']*')|\b(\d+(?:\.\d+)?)\b|(\b[A-Za-z_][\w-]*\b)/g,
            keywords: /^(?:if|then|elif|else|fi|for|in|do|done|while|until|case|esac|function|return|local|export|unset|readonly|declare|source|alias|exit|break|continue|true|false)$/,
            types: /^(?:echo|printf|cd|pwd|ls|ll|mkdir|rmdir|rm|cp|mv|touch|cat|head|tail|less|grep|egrep|fgrep|find|sed|awk|cut|sort|uniq|wc|xargs|curl|wget|git|dotnet|npm|npx|node|python|python3|pip|docker|sudo|chmod|chown|ps|kill|tar|zip|unzip|ssh|scp|which|env|export)$/
        }
    },

    tokenizeCode: function (rawText, lang) {
        if (!rawText) return '';
        var normalized = this.normalizeCodeLang(lang);
        var spec = this._LANG_SPECS[normalized] || this._LANG_SPECS['C#'];
        var regex = new RegExp(spec.regex.source, spec.regex.flags);
        var out = '';
        var lastIdx = 0;
        var m;

        while ((m = regex.exec(rawText)) !== null) {
            if (m.index > lastIdx) {
                out += this.escapeHtml(rawText.slice(lastIdx, m.index));
            }
            var token = m[0];
            var escaped = this.escapeHtml(token);
            var cls = null;

            if (m[1]) {
                cls = 'tok-com';
            } else if (m[2]) {
                cls = normalized === 'JSON' ? 'tok-kw' : 'tok-preproc';
            } else if (m[3]) {
                if (normalized === 'JSON') {
                    var rest = rawText.slice(regex.lastIndex);
                    cls = /^\s*:/.test(rest) ? 'tok-type' : 'tok-str';
                } else {
                    cls = 'tok-str';
                }
            } else if (m[4]) {
                cls = 'tok-num';
            } else if (m[5]) {
                if (normalized === 'HTML' && token.charAt(0) === '<') {
                    cls = 'tok-kw';
                } else if (normalized === 'HTML' && (token === '>' || token === '/>')) {
                    cls = 'tok-kw';
                } else {
                    var after = rawText.slice(regex.lastIndex);
                    if (spec.keywords && spec.keywords.test(token)) {
                        cls = 'tok-kw';
                    } else if (/^\s*\(/.test(after)) {
                        cls = 'tok-fn';
                    } else if (normalized === 'HTML' && /^\s*[:=]/.test(after)) {
                        cls = 'tok-type';
                    } else if ((spec.types && spec.types.test(token)) || (/^[A-Z][a-zA-Z0-9_]*$/.test(token) && normalized !== 'SQL')) {
                        cls = 'tok-type';
                    }
                }
            }

            if (cls) {
                out += '<span class="' + cls + '">' + escaped + '</span>';
            } else {
                out += escaped;
            }

            lastIdx = regex.lastIndex;
            if (token.length === 0) {
                regex.lastIndex++;
            }
        }

        if (lastIdx < rawText.length) {
            out += this.escapeHtml(rawText.slice(lastIdx));
        }

        return out;
    },

    highlightCodeFromText: function (codeEl, rawText, lang) {
        if (!codeEl) return;
        var clean = (rawText || '').replace(/\r\n?/g, '\n');
        if (clean.length === 0) {
            codeEl.innerHTML = '';
            return;
        }
        var html = this.tokenizeCode(clean, lang);
        if (clean.charAt(clean.length - 1) === '\n') {
            html += '<br data-eol="1">';
        }
        codeEl.innerHTML = html;
    },

    /**
     * Tokenizer and syntax highlighter supporting VS Code Dark+ and Light+ token classes.
     */
    highlightCodeElement: function (codeEl, lang) {
        if (!codeEl) return;
        var rawText = this.getCodePlainText(codeEl);
        this.highlightCodeFromText(codeEl, rawText, lang);
    },

    onChecklistToggle: function (checkbox) {
        if (!checkbox) return;
        var parent = this.closest(checkbox, '.notes-checklist-item');
        if (parent) {
            if (checkbox.checked) {
                parent.classList.add('checked');
            } else {
                parent.classList.remove('checked');
            }
        }
        this.notifyContentChanged();
    },

    copyCode: function (button) {
        if (!button) return;
        var card = this.closest(button, '.notes-code-card, .code-block-wrapper');
        if (!card) return;
        var code = card.querySelector('code');
        if (!code) return;

        var text = this.getCodePlainText(code);
        var self = this;
        function showSuccess() {
            button.classList.add('is-copied');
            setTimeout(function () {
                button.classList.remove('is-copied');
            }, 1800);
        }

        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(showSuccess).catch(function () {
                self.fallbackCopyText(text);
                showSuccess();
            });
        } else {
            self.fallbackCopyText(text);
            showSuccess();
        }
    },

    fallbackCopyText: function (text) {
        var ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.left = '-9999px';
        ta.style.top = '-9999px';
        document.body.appendChild(ta);
        ta.focus();
        ta.select();
        try {
            document.execCommand('copy');
        } catch (e) {}
        document.body.removeChild(ta);
    },

    updateToolbarStates: function () {
        this.setButtonActive('btn-format-bold', document.queryCommandState('bold'));
        this.setButtonActive('btn-format-italic', document.queryCommandState('italic'));
        this.setButtonActive('btn-format-underline', document.queryCommandState('underline'));
        this.setButtonActive('btn-format-strike', document.queryCommandState('strikeThrough'));
    },

    setButtonActive: function (id, isActive) {
        var el = document.getElementById(id);
        if (!el) return;
        if (isActive) {
            el.classList.add('active');
        } else {
            el.classList.remove('active');
        }
    },

    closest: function (el, selector) {
        var current = el;
        while (current && current !== document) {
            if (current.nodeType === 1 && current.matches(selector)) {
                return current;
            }
            current = current.parentNode;
        }
        return null;
    },

    activeWebcamStream: null,

    startWebcamPreview: async function (videoElementId) {
        var video = document.getElementById(videoElementId);
        if (!video) return false;
        try {
            if (this.activeWebcamStream) {
                this.stopWebcamPreview(videoElementId);
            }
            var stream = await navigator.mediaDevices.getUserMedia({
                video: { width: { ideal: 1920 }, height: { ideal: 1080 } },
                audio: false
            });
            this.activeWebcamStream = stream;
            video.srcObject = stream;
            await video.play();
            return true;
        } catch (e) {
            console.warn('[notesEditor] startWebcamPreview error:', e);
            return false;
        }
    },

    stopWebcamPreview: function (videoElementId) {
        if (this.activeWebcamStream) {
            this.activeWebcamStream.getTracks().forEach(function (t) { t.stop(); });
            this.activeWebcamStream = null;
        }
        var video = document.getElementById(videoElementId || 'notes-webcam-video');
        if (video) {
            video.srcObject = null;
        }
    },

    captureWebcamFrame: function (videoElementId) {
        var video = document.getElementById(videoElementId);
        if (!video || !video.videoWidth || !video.videoHeight) return '';
        var canvas = document.createElement('canvas');
        canvas.width = video.videoWidth;
        canvas.height = video.videoHeight;
        var ctx = canvas.getContext('2d');
        ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
        var dataUri = canvas.toDataURL('image/jpeg', 0.92);
        this.stopWebcamPreview(videoElementId);
        return dataUri;
    }
};
