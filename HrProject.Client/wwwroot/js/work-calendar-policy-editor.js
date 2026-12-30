const formats = [
    { name: "large", bit: 1, element: "span" },
    { name: "b", bit: 2, element: "strong" },
    { name: "i", bit: 4, element: "em" },
    { name: "u", bit: 8, element: "u" }
];
const sessions = new WeakMap();
const maxLength = 3000;

export function connect(root, initialHtml, callback) {
    const editor = root.querySelector(".policy-editor");
    const events = new AbortController();
    const options = { signal: events.signal };
    sessions.set(root, events);
    editor.innerHTML = initialHtml;
    let savedRuns = readEditor(editor).runs;
    let savedValue = serialize(savedRuns);
    let savedSelection = null;
    let leaveOnTab = false;

    function notify(value, error = null) {
        callback.invokeMethodAsync("UpdatePolicy", value, error);
    }

    function rememberSelection() {
        const selection = document.getSelection();
        const range = selection.rangeCount ? selection.getRangeAt(0) : null;
        if (range && editor.contains(range.commonAncestorContainer))
            savedSelection = range.cloneRange();
    }

    function commit(runs, start, end = start, repaint = false) {
        const value = serialize(runs);
        if (value.length > maxLength && value.length > savedValue.length) {
            if (!repaint) {
                writeEditor(editor, savedRuns);
                selectText(editor, start, end);
            }
            notify(null, "length");
            return;
        }

        const changed = value !== savedValue;
        savedRuns = runs;
        savedValue = value;
        if (repaint) {
            writeEditor(editor, runs);
            editor.focus();
            selectText(editor, start, end);
            rememberSelection();
        }
        notify(changed ? value : null);
    }

    function currentSelection() {
        rememberSelection();
        const state = readEditor(editor);
        const range = savedSelection;
        const start = range ? state.offset(range.startContainer, range.startOffset) : state.length;
        const end = range ? state.offset(range.endContainer, range.endOffset) : start;
        return { ...state, start, end };
    }

    function insertText(text) {
        const { runs, start, end } = currentSelection();
        const before = sliceRuns(runs, 0, start);
        const after = sliceRuns(runs, end, Infinity);
        const style = before.at(-1)?.style ?? after[0]?.style ?? 0;
        commit([...before, { text, style }, ...after], start + text.length, start + text.length, true);
    }

    function onInput(event) {
        if (event.isComposing)
            return;
        const { runs, start, end } = currentSelection();
        commit(runs, start, end);
    }

    editor.addEventListener("input", onInput, options);
    editor.addEventListener("compositionend", onInput, options);
    document.addEventListener("selectionchange", rememberSelection, options);

    editor.addEventListener("beforeinput", event => {
        const insertsLine = ["insertParagraph", "insertLineBreak"].includes(event.inputType)
            || (event.inputType === "insertText" && event.data === "|");
        if (event.isComposing || !insertsLine)
            return;
        event.preventDefault();
        insertText("\n");
    }, options);
    editor.addEventListener("keydown", event => {
        if (event.key === "Escape") {
            leaveOnTab = true;
            return;
        }
        const allowNavigation = leaveOnTab;
        leaveOnTab = false;
        if (event.key !== "Tab" || allowNavigation || event.shiftKey || event.ctrlKey || event.altKey || event.metaKey || event.isComposing)
            return;
        event.preventDefault();
        insertText("\t");
    }, options);
    editor.addEventListener("paste", event => {
        event.preventDefault();
        const text = event.clipboardData?.getData("text/plain");
        if (text)
            insertText(text.replace(/\r\n?|\|/g, "\n"));
    }, options);
    editor.addEventListener("drop", event => event.preventDefault(), options);

    root.querySelectorAll("[data-format]").forEach(button => {
        button.addEventListener("mousedown", event => event.preventDefault(), options);
        button.addEventListener("click", () => {
            const { runs, start, end } = currentSelection();
            if (start === end) {
                notify(null, "selection");
                return;
            }
            const { bit } = formats.find(format => format.name === button.dataset.format);
            const selected = sliceRuns(runs, start, end);
            const remove = selected.every(run => run.style & bit);
            for (const run of selected)
                run.style = remove ? run.style & ~bit : run.style | bit;
            commit([...sliceRuns(runs, 0, start), ...selected, ...sliceRuns(runs, end, Infinity)], start, end, true);
        }, options);
    });
}

export function disconnect(root) {
    sessions.get(root)?.abort();
    sessions.delete(root);
}

function readEditor(editor) {
    const runs = [];
    const points = new Map();
    let length = 0;

    function append(text, style) {
        if (text.length === 0)
            return;
        const last = runs.at(-1);
        if (last?.style === style)
            last.text += text;
        else
            runs.push({ text, style });
        length += text.length;
    }

    function visit(node, style) {
        if (node.nodeType === Node.TEXT_NODE) {
            points.set(node, length);
            append(node.data.replaceAll("\u00a0", " "), style);
            return;
        }
        if (node.nodeType !== Node.ELEMENT_NODE)
            return;
        if (node.tagName === "BR") {
            if (!node.hasAttribute("data-editor-filler") && (node.nextSibling || node.previousSibling))
                append("\n", style);
            return;
        }

        const offsets = [];
        points.set(node, offsets);
        const nodeStyle = inlineStyle(node) | style;
        [...node.childNodes].forEach((child, index) => {
            const block = child.nodeName === "DIV" || child.nodeName === "P";
            const previousBlock = child.previousSibling?.nodeName === "DIV" || child.previousSibling?.nodeName === "P";
            if ((block || previousBlock) && index > 0)
                append("\n", nodeStyle);
            offsets.push(length);
            visit(child, nodeStyle);
        });
        offsets.push(length);
    }

    visit(editor, 0);
    return {
        runs, length,
        offset(node, index) {
            const point = points.get(node);
            return typeof point === "number" ? point + index : point?.[index] ?? length;
        }
    };
}

function inlineStyle(node) {
    let style = 0;
    if (node.style.fontSize === "1.25em") style |= 1;
    if (["STRONG", "B"].includes(node.tagName) || node.style.fontWeight === "bold") style |= 2;
    if (["EM", "I"].includes(node.tagName) || node.style.fontStyle === "italic") style |= 4;
    if (node.tagName === "U" || node.style.textDecorationLine === "underline") style |= 8;
    return style;
}

function sliceRuns(runs, start, end) {
    const result = [];
    let position = 0;
    for (const run of runs) {
        const left = Math.max(0, start - position);
        const right = Math.min(run.text.length, end - position);
        if (left < right)
            result.push({ text: run.text.slice(left, right), style: run.style });
        position += run.text.length;
    }
    return result;
}

function serialize(runs) {
    let value = "";
    let active = [];
    for (const { text, style } of runs) {
        const next = formats.filter(format => style & format.bit);
        let shared = 0;
        while (shared < active.length && active[shared] === next[shared])
            shared++;
        for (const format of active.slice(shared).reverse())
            value += `[/${format.name}]`;
        for (const format of next.slice(shared))
            value += `[${format.name}]`;
        value += text;
        active = next;
    }
    for (const format of active.reverse())
        value += `[/${format.name}]`;
    return value;
}

function writeEditor(editor, runs) {
    const fragment = document.createDocumentFragment();
    for (const { text, style } of runs) {
        let node = document.createTextNode(text);
        for (const format of [...formats].reverse()) {
            if (!(style & format.bit))
                continue;
            const wrapper = document.createElement(format.element);
            if (format.name === "large")
                wrapper.style.fontSize = "1.25em";
            wrapper.append(node);
            node = wrapper;
        }
        fragment.append(node);
    }
    if (runs.at(-1)?.text.endsWith("\n")) {
        const filler = document.createElement("br");
        filler.dataset.editorFiller = "";
        fragment.append(filler);
    }
    editor.replaceChildren(fragment);
}

function selectText(editor, start, end) {
    function pointAt(offset) {
        const walker = document.createTreeWalker(editor, NodeFilter.SHOW_TEXT);
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
            if (offset <= node.length)
                return [node, offset];
            offset -= node.length;
        }
        return [editor, editor.childNodes.length];
    }

    const range = document.createRange();
    range.setStart(...pointAt(start));
    range.setEnd(...pointAt(end));
    const selection = document.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
}
