(() => {
    const isPhone = element => element instanceof HTMLInputElement && element.hasAttribute("data-hr-phone");
    const digitsIn = text => text.replace(/[๐-๙]/g, digit => String(digit.charCodeAt(0) - 0x0e50)).replace(/\D/g, "");

    function format(text, showTrailingSeparator) {
        let digits = digitsIn(text);
        if (text.trimStart().startsWith("+")) {
            if (!digits.startsWith("66")) return digits ? "+" + digits.slice(0, 15) : "+";
            digits = "0" + digits.slice(2).replace(/^0/, "");
        }

        const firstGroup = digits.startsWith("02") ? 2 : 3;
        const secondGroupEnd = firstGroup + 3;
        digits = digits.slice(0, secondGroupEnd + 4);
        let result = digits.slice(0, firstGroup);
        if (digits.length > firstGroup || (showTrailingSeparator && digits.length === firstGroup))
            result += "-" + digits.slice(firstGroup, secondGroupEnd);
        if (digits.length > secondGroupEnd)
            result += "-" + digits.slice(secondGroupEnd);
        return result;
    }

    function movePastSeparator(event) {
        const input = event.target;
        if (!isPhone(input) || input.selectionStart !== input.selectionEnd) return;
        const position = input.selectionStart;
        if (event.inputType === "deleteContentBackward" && input.value[position - 1] === "-")
            input.setSelectionRange(position - 1, position - 1);
        if (event.inputType === "deleteContentForward" && input.value[position] === "-")
            input.setSelectionRange(position + 1, position + 1);
    }

    function formatInput(event) {
        const input = event.target;
        if (!isPhone(input) || event.isComposing) return;

        const text = input.value;
        const position = input.selectionStart ?? text.length;
        const trailing = event.type !== "change";
        const formatted = format(text, trailing);
        if (formatted === text) return;

        input.value = formatted;
        if (!trailing) return;

        // Keep the caret at the same digit even when separators are added or removed.
        const digitsToRight = digitsIn(text.slice(position)).length;
        let caret = formatted.length;
        let remaining = digitsToRight;
        while (caret > 0 && remaining > 0) {
            caret--;
            if (formatted[caret] >= "0" && formatted[caret] <= "9") remaining--;
        }
        input.setSelectionRange(caret, caret);
    }

    document.addEventListener("beforeinput", movePastSeparator, true);
    document.addEventListener("input", formatInput, true);
    document.addEventListener("change", formatInput, true);
    document.addEventListener("compositionend", formatInput, true);
})();
