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
    currentDotNetHelper: null,
    editorEl: null,
    currentNoteId: null,
    savedRange: null,
    hasDirtyChanges: false,
    _selectionChangeHandler: null,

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
        clearTimeout(this.debounceTimer);
        this.debounceTimer = null;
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

        // Nasłuchiwanie zmian w treści z debouncem 500ms (ochrona przed lagowaniem UI przy pisaniu)
        editorEl.oninput = function () {
            self.hasDirtyChanges = true;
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

        // Obsługa klawiszy (Enter w checklistach, Tab w blokach kodu, skróty Cmd/Ctrl)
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

            // Tab w bloku kodu (wstawia 4 spacje zamiast gubić fokus)
            if (e.key === 'Tab') {
                var sel = window.getSelection();
                if (sel && sel.anchorNode) {
                    var codeNode = self.closest(sel.anchorNode, 'code');
                    if (codeNode) {
                        e.preventDefault();
                        document.execCommand('insertText', false, '    ');
                        return;
                    }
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

            window.addEventListener('keydown', function (e) {
                if (e.key === 'Escape') {
                    var lightboxClose = document.querySelector('.image-lightbox-overlay .lightbox-close-btn');
                    if (lightboxClose) {
                        lightboxClose.click();
                    }
                }
            });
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
                'contenteditable': true,
                'spellcheck': true,
                'type': true,
                'checked': true,
                'value': true,
                'selected': true,
                'title': true,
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

    /**
     * Inserts an interactive code card block with language selection and copy button.
     */
    insertCodeBlock: function (language) {
        var lang = language || 'C#';
        var placeholder = '// Napisz lub wklej swój kod ' + lang + ' tutaj...\n';
        if (lang === 'Python') placeholder = '# Napisz lub wklej swój kod Python tutaj...\n';
        if (lang === 'SQL') placeholder = '-- Napisz lub wklej swoje zapytanie SQL tutaj...\nSELECT * FROM studenci;\n';

        var html = '<div class="notes-code-card" contenteditable="false" data-lang="' + lang + '">' +
            '<div class="notes-code-header" contenteditable="false">' +
            '<div class="code-header-left" contenteditable="false">' +
            '<span class="code-lang-badge" contenteditable="false">💻</span>' +
            '<select class="code-lang-select" contenteditable="false">' +
            '<option value="C#"' + (lang === 'C#' ? ' selected' : '') + '>C#</option>' +
            '<option value="Python"' + (lang === 'Python' ? ' selected' : '') + '>Python</option>' +
            '<option value="SQL"' + (lang === 'SQL' ? ' selected' : '') + '>SQL</option>' +
            '<option value="JavaScript"' + (lang === 'JavaScript' ? ' selected' : '') + '>JavaScript</option>' +
            '<option value="C++"' + (lang === 'C++' ? ' selected' : '') + '>C++</option>' +
            '<option value="Java"' + (lang === 'Java' ? ' selected' : '') + '>Java</option>' +
            '<option value="HTML"' + (lang === 'HTML' ? ' selected' : '') + '>HTML/XML</option>' +
            '</select>' +
            '</div>' +
            '<div class="code-header-actions" contenteditable="false">' +
            '<button type="button" class="code-format-btn" contenteditable="false" title="Podświetl składnię kodu">🎨 Koloruj</button>' +
            '<button type="button" class="code-copy-btn" contenteditable="false" title="Kopiuj do schowka">Kopiuj</button>' +
            '</div>' +
            '</div>' +
            '<pre contenteditable="false"><code contenteditable="true" spellcheck="false">' + placeholder + '</code></pre>' +
            '</div><p><br></p>';

        document.execCommand('insertHTML', false, html);
        this.notifyContentChanged();
    },

    onCodeLangSelect: function (selectEl) {
        if (!selectEl) return;
        var card = this.closest(selectEl, '.notes-code-card');
        if (!card) return;
        var lang = selectEl.value;
        card.setAttribute('data-lang', lang);
        var codeEl = card.querySelector('code');
        if (codeEl) {
            this.highlightCodeElement(codeEl, lang);
        }
        this.notifyContentChanged();
    },

    onCodeBlur: function (codeEl) {
        if (!codeEl) return;
        var card = this.closest(codeEl, '.notes-code-card');
        var lang = card ? card.getAttribute('data-lang') || 'C#' : 'C#';
        this.highlightCodeElement(codeEl, lang);
        this.notifyContentChanged();
    },

    highlightBlock: function (buttonEl) {
        if (!buttonEl) return;
        var card = this.closest(buttonEl, '.notes-code-card');
        if (!card) return;
        var codeEl = card.querySelector('code');
        var lang = card.getAttribute('data-lang') || 'C#';
        if (codeEl) {
            this.highlightCodeElement(codeEl, lang);
            var orig = buttonEl.innerText;
            buttonEl.innerText = 'Gotowe! ✓';
            buttonEl.style.color = '#34d399';
            setTimeout(function () {
                buttonEl.innerText = orig;
                buttonEl.style.color = '';
            }, 1400);
        }
    },

    highlightAllCodeBlocks: function () {
        if (!this.editorEl) return;
        var cards = this.editorEl.querySelectorAll('.notes-code-card');
        for (var i = 0; i < cards.length; i++) {
            var card = cards[i];
            var lang = card.getAttribute('data-lang') || 'C#';
            var codeEl = card.querySelector('code');
            if (codeEl) {
                this.highlightCodeElement(codeEl, lang);
            }
        }
    },

    /**
     * Tokenizer and syntax highlighter supporting keywords, strings, comments, numbers, and functions.
     */
    highlightCodeElement: function (codeEl, lang) {
        if (!codeEl) return;
        var rawText = codeEl.innerText;
        if (!rawText || rawText.trim() === '') return;

        var tokens = [];
        var placeholderIndex = 0;

        function saveToken(content, cssClass) {
            var key = '___TOK_' + (placeholderIndex++) + '___';
            tokens.push({ key: key, html: '<span class="' + cssClass + '">' + content + '</span>' });
            return key;
        }

        // Krok 1: Bezpieczne kodowanie HTML znaków specjalnych
        var safe = rawText
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');

        // Krok 2: Komentarze i łańcuchy znaków (chronione przed zamianą słów kluczowych)
        if (lang === 'Python') {
            safe = safe.replace(/(#[^\n]*)/g, function (m) { return saveToken(m, 'tok-com'); });
            safe = safe.replace(/("""[\s\S]*?"""|'''[\s\S]*?'''|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')/g, function (m) { return saveToken(m, 'tok-str'); });
        } else if (lang === 'SQL') {
            safe = safe.replace(/(--[^\n]*|\/\*[\s\S]*?\*\/)/g, function (m) { return saveToken(m, 'tok-com'); });
            safe = safe.replace(/('(?:''|[^'])*')/g, function (m) { return saveToken(m, 'tok-str'); });
        } else {
            // C#, Java, JS, C++
            safe = safe.replace(/(\/\/[^\n]*|\/\*[\s\S]*?\*\/)/g, function (m) { return saveToken(m, 'tok-com'); });
            safe = safe.replace(/(@?"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')/g, function (m) { return saveToken(m, 'tok-str'); });
        }

        // Krok 3: Słowa kluczowe (Keywords)
        var kwRegex;
        if (lang === 'Python') {
            kwRegex = /\b(and|as|assert|async|await|break|class|continue|def|del|elif|else|except|False|finally|for|from|global|if|import|in|is|lambda|None|nonlocal|not|or|pass|raise|return|True|try|while|with|yield|self)\b/g;
        } else if (lang === 'SQL') {
            kwRegex = /\b(SELECT|FROM|WHERE|INSERT|INTO|UPDATE|DELETE|JOIN|LEFT|RIGHT|INNER|OUTER|ON|GROUP|BY|ORDER|HAVING|LIMIT|CREATE|TABLE|DROP|ALTER|PRIMARY|KEY|FOREIGN|REFERENCES|AND|OR|NOT|IN|IS|NULL|AS|UNION|ALL|DISTINCT|VALUES|SET|COUNT|SUM|AVG|MAX|MIN|CASE|WHEN|THEN|ELSE|END)\b/gi;
        } else if (lang === 'JavaScript') {
            kwRegex = /\b(const|let|var|function|return|if|else|for|while|do|switch|case|break|continue|default|import|from|export|class|extends|new|this|super|async|await|try|catch|finally|throw|typeof|instanceof|void|delete|in|of|null|undefined|true|false)\b/g;
        } else {
            // C# domyślnie
            kwRegex = /\b(abstract|as|base|bool|break|byte|case|catch|char|checked|class|const|continue|decimal|default|delegate|do|double|else|enum|event|explicit|extern|false|finally|fixed|float|for|foreach|goto|if|implicit|in|int|interface|internal|is|lock|long|namespace|new|null|object|operator|out|override|params|private|protected|public|readonly|ref|return|sbyte|sealed|short|sizeof|stackalloc|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unsafe|ushort|using|virtual|void|volatile|while|async|await|var|record|init|get|set|value|yield|Task|List|Dictionary)\b/g;
        }

        safe = safe.replace(kwRegex, function (m) { return saveToken(m, 'tok-kw'); });

        // Krok 4: Liczby
        safe = safe.replace(/\b(\d+(?:\.\d+)?)\b/g, function (m) { return saveToken(m, 'tok-num'); });

        // Krok 5: Nazwy funkcji wywoływanych
        safe = safe.replace(/\b([a-zA-Z_]\w*)(?=\s*\()/g, function (m) { return saveToken(m, 'tok-fn'); });

        // Krok 6: Przywrócenie wszystkich stokenizowanych fragmentów
        for (var t = 0; t < tokens.length; t++) {
            safe = safe.replace(tokens[t].key, tokens[t].html);
        }

        codeEl.innerHTML = safe;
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
        var card = this.closest(button, '.notes-code-card');
        if (!card) return;
        var code = card.querySelector('code');
        if (!code) return;

        var text = code.innerText;
        var self = this;
        function showSuccess() {
            var orig = button.innerText;
            button.innerText = 'Skopiowano! ✓';
            button.style.color = '#34d399';
            setTimeout(function () {
                button.innerText = orig;
                button.style.color = '';
            }, 2000);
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
        var video = document.getElementById(videoElementId);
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
