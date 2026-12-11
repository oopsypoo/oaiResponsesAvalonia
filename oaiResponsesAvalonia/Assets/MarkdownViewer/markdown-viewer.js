window.markdownViewer = (function () {
    let searchMarks = [];
    let activeSearchIndex = -1;
    let searchQuery = "";

    function setHighlightTheme(href) {
        const link = document.getElementById("highlight-theme");
        if (!link) return;
        link.href = href;
    }

    function setPageTheme(href) {
        const link = document.getElementById("page-theme");
        if (!link) return;
        link.href = href;
    }

    function setContent(html) {
        const root = document.getElementById("markdown-root");
        if (!root) return;

        root.innerHTML = html || "";
        searchMarks = [];
        activeSearchIndex = -1;
        searchQuery = "";

        applyHighlighting(root);
        addCopyButtons(root);
        addSvgPreviews(root);
    }

    function applyHighlighting(root) {
        if (!window.hljs || !root) return;

        root.querySelectorAll("pre > code:not([data-highlighted])").forEach(function (codeBlock) {
            hljs.highlightElement(codeBlock);
        });
    }

    function addSvgPreviews(root) {
        if (!root) return;

        root.querySelectorAll("pre > code").forEach(function (codeBlock) {
            const isSvg = Array.from(codeBlock.classList).some(function (className) {
                return className.toLowerCase() === "language-svg";
            });
            if (!isSvg) return;

            const wrapper = codeBlock.parentElement?.parentElement;
            if (!wrapper || !wrapper.classList.contains("code-block-wrapper") || wrapper.querySelector(".svg-preview"))
                return;

            const preview = document.createElement("div");
            preview.className = "svg-preview";

            const label = document.createElement("div");
            label.className = "svg-preview-label";
            label.textContent = "Preview";

            const frame = document.createElement("iframe");
            frame.className = "svg-preview-frame";
            frame.title = "SVG preview";
            frame.setAttribute("sandbox", "");

            const svg = codeBlock.textContent || "";
            frame.srcdoc = "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\"><style>html,body{width:100%;height:100%;margin:0;overflow:hidden}svg{width:100%;height:100%;display:block}</style></head><body>" + svg + "</body></html>";

            preview.appendChild(label);
            preview.appendChild(frame);
            wrapper.insertBefore(preview, wrapper.firstChild);
        });
    }

    function addCopyButtons(root) {
        if (!root) return;

        const codeBlocks = root.querySelectorAll("pre > code");

        codeBlocks.forEach(function (codeBlock) {
            const pre = codeBlock.parentElement;
            if (!pre) return;

            if (pre.parentElement && pre.parentElement.classList.contains("code-block-wrapper")) {
                return;
            }

            const wrapper = document.createElement("div");
            wrapper.className = "code-block-wrapper";

            pre.parentNode.insertBefore(wrapper, pre);
            wrapper.appendChild(pre);

            const button = document.createElement("button");
            button.className = "code-copy-button";
            button.type = "button";
            button.textContent = "Copy";

            button.addEventListener("click", function () {
                const codeText = codeBlock.textContent || "";

                if (window.chrome && window.chrome.webview) {
                    window.chrome.webview.postMessage("copy-code:" + codeText);
                }

                button.textContent = "Copied";
                button.classList.add("copied");

                setTimeout(function () {
                    button.textContent = "Copy";
                    button.classList.remove("copied");
                }, 1200);
            });

            wrapper.appendChild(button);
        });
    }

    function clearSearchMarks(root) {
        root.querySelectorAll("mark.docs-search-match").forEach(function (mark) {
            mark.replaceWith(document.createTextNode(mark.textContent || ""));
        });
        root.normalize();
        searchMarks = [];
        activeSearchIndex = -1;
    }

    function findMatches(query) {
        const root = document.getElementById("markdown-root");
        if (!root) return "0:0";

        clearSearchMarks(root);
        searchQuery = (query || "").trim();
        if (!searchQuery) return "0:0";

        const normalizedQuery = searchQuery.toLocaleLowerCase();
        const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
            acceptNode: function (node) {
                const parent = node.parentElement;
                if (!parent || parent.closest(".code-copy-button, script, style"))
                    return NodeFilter.FILTER_REJECT;
                return NodeFilter.FILTER_ACCEPT;
            }
        });
        const textNodes = [];
        while (walker.nextNode()) textNodes.push(walker.currentNode);

        textNodes.forEach(function (textNode) {
            const text = textNode.nodeValue || "";
            const lowerText = text.toLocaleLowerCase();
            let fromIndex = 0;
            const matches = [];

            while (fromIndex < lowerText.length) {
                const matchIndex = lowerText.indexOf(normalizedQuery, fromIndex);
                if (matchIndex < 0) break;
                matches.push(matchIndex);
                fromIndex = matchIndex + searchQuery.length;
            }

            const marks = [];
            matches.reverse().forEach(function (matchIndex) {
                const range = document.createRange();
                range.setStart(textNode, matchIndex);
                range.setEnd(textNode, matchIndex + searchQuery.length);

                const mark = document.createElement("mark");
                mark.className = "docs-search-match";
                range.surroundContents(mark);
                marks.unshift(mark);
            });
            searchMarks.push(...marks);
        });

        activeSearchIndex = searchMarks.length ? 0 : -1;
        if (activeSearchIndex >= 0) searchMarks[activeSearchIndex].classList.add("active");
        return searchMarks.length + ":" + (activeSearchIndex + 1);
    }

    function moveToNextMatch(direction) {
        if (!searchMarks.length) return "0:0";

        searchMarks.forEach(function (mark) { mark.classList.remove("active"); });
        activeSearchIndex = (activeSearchIndex + direction + searchMarks.length) % searchMarks.length;
        const activeMark = searchMarks[activeSearchIndex];
        activeMark.classList.add("active");
        activeMark.scrollIntoView({ behavior: "smooth", block: "center" });
        return searchMarks.length + ":" + (activeSearchIndex + 1);
    }

    return {
        setContent: setContent,
        setHighlightTheme: setHighlightTheme,
        setPageTheme: setPageTheme,
        findMatches: findMatches,
        moveToNextMatch: moveToNextMatch
    };
})();
