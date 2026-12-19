// Adds an "Accountra Connector" card to the "Choose an operation" grid, styled by cloning the
// existing last card. Clicking it downloads the Windows connector. Nothing else on the page changes.
(function () {
  var DOWNLOAD = "/accountra-connector/download/AccountraTallyConnector-2.4.0.zip";
  var TITLE = "Accountra Connector";
  var DESC = "Download the Windows app that connects TallyPrime to AI models like Claude.";
  var MARK = "data-accountra-connector";

  function findCard(text) {
    var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    var node;
    while ((node = walker.nextNode())) {
      if (node.nodeValue.trim() !== text) continue;
      // Climb to the card: the ancestor whose parent is the grid (a parent with 6+ element children).
      var el = node.parentElement;
      while (el && el.parentElement && el.parentElement.children.length < 6) el = el.parentElement;
      if (el && el.parentElement) return el;
    }
    return null;
  }

  function setText(root, from, to) {
    var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    var node;
    while ((node = walker.nextNode())) if (node.nodeValue.trim() === from) { node.nodeValue = to; return true; }
    return false;
  }

  function addCard() {
    if (document.querySelector("[" + MARK + "]")) return true;
    var last = findCard("GSTR 9 Return Summary");
    if (!last) return false;
    var grid = last.parentElement;
    var card = last.cloneNode(true); // a clone carries no React handlers
    card.setAttribute(MARK, "1");
    card.removeAttribute("data-loc");
    var count = Array.prototype.filter.call(grid.children, function (c) { return !c.hasAttribute(MARK); }).length;
    var oldNum = String(count).padStart(2, "0");
    setText(card, oldNum, String(count + 1).padStart(2, "0"));
    setText(card, "GSTR 9 Return Summary", TITLE);
    var walker = document.createTreeWalker(card, NodeFilter.SHOW_TEXT);
    var node;
    while ((node = walker.nextNode())) if (node.nodeValue.indexOf("GSTR-1") >= 0) { node.nodeValue = DESC; break; }
    // Use the download icon from the "Rounding Off" card if it is there.
    var round = findCard("Rounding Off");
    var icon = round && round.querySelector("svg"), mine = card.querySelector("svg");
    if (icon && mine) mine.replaceWith(icon.cloneNode(true));
    var open = function (e) {
      e.preventDefault(); e.stopPropagation();
      var a = document.createElement("a");
      a.href = DOWNLOAD; a.download = "AccountraTallyConnector-2.4.0.zip";
      document.body.appendChild(a); a.click(); a.remove();
    };
    card.addEventListener("click", open, true);
    card.style.cursor = "pointer";
    card.setAttribute("title", "Download Accountra Connector for Windows");
    if (card.tagName === "BUTTON") card.type = "button";
    grid.appendChild(card);
    return true;
  }

  var pending = false;
  new MutationObserver(function () {
    if (pending) return;
    pending = true;
    requestAnimationFrame(function () { pending = false; addCard(); });
  }).observe(document.documentElement, { childList: true, subtree: true });
  if (document.readyState !== "loading") addCard(); else document.addEventListener("DOMContentLoaded", addCard);
})();
