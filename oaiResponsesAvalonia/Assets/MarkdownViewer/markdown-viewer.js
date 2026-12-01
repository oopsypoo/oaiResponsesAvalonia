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
    }

    function applyHighlighting(root) {
        if (!window.hljs || !root) return;

        root.querySelectorAll("pre > code:not([data-highlighted])").forEach(function (codeBlock) {
            hljs.highlightElement(codeBlock);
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
            let matchIndex = lowerText.indexOf(normalizedQuery, fromIndex);
            if (matchIndex < 0) return;

            const fragment = document.createDocumentFragment();
            while (matchIndex >= 0) {
                if (matchIndex > fromIndex)
                    fragment.appendChild(document.createTextNode(text.slice(fromIndex, matchIndex)));

                const mark = document.createElement("mark");
                mark.className = "docs-search-match";
                mark.textContent = text.slice(matchIndex, matchIndex + searchQuery.length);
                fragment.appendChild(mark);
                searchMarks.push(mark);

                fromIndex = matchIndex + searchQuery.length;
                matchIndex = lowerText.indexOf(normalizedQuery, fromIndex);
            }

            if (fromIndex < text.length)
                fragment.appendChild(document.createTextNode(text.slice(fromIndex)));
            textNode.parentNode.replaceChild(fragment, textNode);
        });

        if (searchMarks.length > 0) {
            activeSearchIndex = 0;
            updateActiveSearchMark();
        }

        return (searchMarks.length > 0 ? 1 : 0) + ":" + searchMarks.length;
    }

    function updateActiveSearchMark() {
        searchMarks.forEach(function (mark, index) {
            mark.classList.toggle("active", index === activeSearchIndex);
        });
        const activeMark = searchMarks[activeSearchIndex];
        if (activeMark) activeMark.scrollIntoView({ block: "center", inline: "nearest" });
    }

    function moveSearch(direction) {
        if (searchMarks.length === 0) return "0:0";
        activeSearchIndex = (activeSearchIndex + direction + searchMarks.length) % searchMarks.length;
        updateActiveSearchMark();
        return (activeSearchIndex + 1) + ":" + searchMarks.length;
    }

    function clearSearch() {
        const root = document.getElementById("markdown-root");
        if (root) clearSearchMarks(root);
        searchQuery = "";
        return "0:0";
    }

    function refreshHighlighting() {
        const root = document.getElementById("markdown-root");
        if (!root) return;

        applyHighlighting(root);
    }

    return {
        setContent: setContent,
        setPageTheme: setPageTheme,
        setHighlightTheme: setHighlightTheme,
        refreshHighlighting: refreshHighlighting,
        search: findMatches,
        moveSearch: moveSearch,
        clearSearch: clearSearch
    };
})();
