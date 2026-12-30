// Shows why each title is in "More Like This" on Jellyfin's details page. Matchmaker adds this
// script to the web client. The page isn't built for that, so every step checks that what it
// needs is there. If anything is missing, the page stays as Jellyfin made it.
(function () {
    'use strict';

    var tooltipId = 'matchmakerTooltip';
    var seen = 'data-matchmaker';
    var summaries = new WeakMap();
    var pending = 0;
    var tooltip = null;
    var tooltipCard = null;

    function addStyles() {
        var style = document.createElement('style');
        style.textContent =
            '.matchmaker-caption{white-space:normal;display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:2;opacity:.75;font-style:italic}'
            + '#' + tooltipId + '{position:fixed;z-index:1100;box-sizing:border-box;width:20em;max-width:calc(100vw - 16px);padding:.7em .9em;'
            + 'border-radius:.4em;background:#202020;color:#fff;box-shadow:0 .2em 1em rgba(0,0,0,.6);font-size:.9em;line-height:1.35;pointer-events:none}'
            + '#' + tooltipId + ' div{display:flex;justify-content:space-between;gap:1em;padding:.15em 0}'
            + '#' + tooltipId + ' small{display:block;opacity:.7}'
            + '#' + tooltipId + ' b{font-weight:normal;font-variant-numeric:tabular-nums;white-space:nowrap}'
            // Manual matches look as they do in the preview on the settings page.
            + '#' + tooltipId + '.matchmaker-in-set{box-shadow:inset 3px 0 #00a4dc,0 .2em 1em rgba(0,0,0,.6)}'
            + '#' + tooltipId + ' .matchmaker-set{color:#00a4dc;font-weight:600}'
            + '#' + tooltipId + ' .matchmaker-set b{font-weight:inherit}'
            + '#' + tooltipId + ' .matchmaker-negative{color:#ef7a6e}'
            + '#' + tooltipId + ' .matchmaker-total{font-weight:600;margin-top:.3em;padding-top:.45em;border-top:1px solid rgba(255,255,255,.2)}'
            + '#' + tooltipId + ' .matchmaker-total:first-child{margin-top:0;padding-top:.15em;border-top:0}'
            + '#' + tooltipId + ' .matchmaker-total b{font-weight:inherit}';
        document.head.appendChild(style);
    }

    // The id of the title being viewed, from an address such as #/details?id=...
    function viewedId() {
        var match = /^#!?\/?details\b.*[?&]id=([0-9a-f-]{32,36})/i.exec(location.hash);
        return match ? match[1] : null;
    }

    function hideTooltip() {
        if (tooltip) tooltip.remove();
        if (tooltipCard) tooltipCard.removeAttribute('aria-describedby');
        tooltip = tooltipCard = null;
    }

    function formatPoints(points) {
        return (points < 0 ? '\u2212' : '+') + Math.abs(points).toFixed(1);
    }

    function showTooltip(card) {
        var summary = summaries.get(card);
        if (!summary || tooltipCard === card) return;
        hideTooltip();

        tooltip = document.createElement('div');
        tooltip.id = tooltipId;
        tooltip.setAttribute('role', 'tooltip');
        if (summary.InSet) tooltip.className = 'matchmaker-in-set';
        summary.Lines.forEach(function (line) {
            var row = document.createElement('div');
            if (line.IsSet) row.className = 'matchmaker-set';
            else if (line.Points < 0) row.className = 'matchmaker-negative';
            var label = document.createElement('span');
            label.textContent = line.Label;
            if (line.Detail) {
                var detail = document.createElement('small');
                detail.textContent = line.Detail;
                label.appendChild(detail);
            }
            row.appendChild(label);
            // With a very low threshold, a listed reason's points can round to zero.
            if (line.Points) {
                var points = document.createElement('b');
                points.textContent = formatPoints(line.Points);
                row.appendChild(points);
            }
            tooltip.appendChild(row);
        });

        // The score, which counts the reasons that are too small to list.
        var total = document.createElement('div');
        total.className = 'matchmaker-total';
        var totalLabel = document.createElement('span');
        totalLabel.textContent = 'Total';
        var score = document.createElement('b');
        score.textContent = summary.Total.toFixed(1);
        total.appendChild(totalLabel);
        total.appendChild(score);
        tooltip.appendChild(total);
        document.body.appendChild(tooltip);
        tooltipCard = card;
        card.setAttribute('aria-describedby', tooltipId);

        // Always above the card, whatever the length. Near the top of the window it covers part of
        // the card instead of moving below; clicks pass through it.
        var box = card.getBoundingClientRect();
        var left = box.left + (box.width - tooltip.offsetWidth) / 2;
        var top = box.top - tooltip.offsetHeight - 4;
        tooltip.style.left = Math.max(8, Math.min(left, window.innerWidth - tooltip.offsetWidth - 8)) + 'px';
        tooltip.style.top = Math.max(8, top) + 'px';
    }

    function decorate(card, summary) {
        if (!summary) return;
        summaries.set(card, summary);

        // Jellyfin puts the title and year straight into the card's box, or into a footer in some layouts.
        var footer = card.querySelector('.cardFooter:not(.innerCardFooter)') || card.querySelector('.cardBox');
        if (footer && summary.Caption.length) {
            var caption = document.createElement('div');
            caption.className = 'cardText cardText-secondary cardTextCentered matchmaker-caption';
            caption.textContent = summary.Caption.join(' \u00b7 ');
            footer.appendChild(caption);
        }

        card.addEventListener('pointerenter', function (event) {
            if (event.pointerType !== 'touch') showTooltip(card);
        });
        card.addEventListener('pointerleave', hideTooltip);
        card.addEventListener('focusin', function () {
            // Keyboards and remotes only: a click also focuses the card.
            if (card.matches(':focus-visible, :has(:focus-visible)')) showTooltip(card);
        });
        card.addEventListener('focusout', hideTooltip);
    }

    function update() {
        pending = 0;
        if (tooltipCard && !tooltipCard.isConnected) hideTooltip();

        var id = viewedId();
        var api = window.ApiClient;
        if (!id || !api) return;

        // Jellyfin keeps recent pages in the document, hidden.
        var cards = Array.from(document.querySelectorAll('.page:not(.hide) #similarCollapsible .similarContent .card[data-id]:not([' + seen + '])'));
        if (!cards.length) return;
        cards.forEach(function (card) { card.setAttribute(seen, ''); });

        var ids = cards.map(function (card) { return card.getAttribute('data-id'); });
        api.getJSON(api.getUrl('Matchmaker/Reasons/' + id, { ids: ids.join(',') })).then(function (reasons) {
            cards.forEach(function (card, i) { decorate(card, reasons[ids[i].replace(/-/g, '').toLowerCase()]); });
        }).catch(function (error) {
            console.debug('Matchmaker: no reasons for More Like This', error);
        });
    }

    function schedule() {
        if (!pending) pending = setTimeout(update, 100);
    }

    function start() {
        addStyles();
        new MutationObserver(schedule).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
        window.addEventListener('hashchange', hideTooltip);
        window.addEventListener('popstate', hideTooltip);
        document.addEventListener('scroll', hideTooltip, true);
        schedule();
    }

    start();
})();
