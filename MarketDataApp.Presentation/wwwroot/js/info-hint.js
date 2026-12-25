// "Nedir?" bilgi kartları: tıklayınca aç/kapat, dışarı tıklayınca veya ESC ile kapat.
// Masaüstünde ekran kenarına göre hizalar, mobilde tetikleyicinin hemen altına sabitler.
(function () {
    function closeAll(except) {
        document.querySelectorAll('.info-hint.open').forEach(function (el) {
            if (el !== except) el.classList.remove('open');
        });
    }

    function fitToViewport(hint) {
        hint.classList.remove('align-right');
        var pop = hint.querySelector('.info-hint-popover');
        if (!pop) return;
        var rect = hint.getBoundingClientRect();

        if (window.innerWidth <= 640) {
            var topPx = Math.min(window.innerHeight - 260, Math.max(12, rect.bottom + 8));
            pop.style.setProperty('--popover-top', Math.round(topPx) + 'px');
            return;
        }

        var popWidth = Math.min(360, window.innerWidth - 24);
        if (rect.left + popWidth > window.innerWidth - 16) {
            hint.classList.add('align-right');
        }
    }

    function init() {
        document.querySelectorAll('.info-hint').forEach(function (hint) {
            var trigger = hint.querySelector('.info-hint-trigger');
            if (!trigger) return;

            hint.addEventListener('mouseenter', function () { fitToViewport(hint); });

            trigger.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();
                var willOpen = !hint.classList.contains('open');
                closeAll(hint);
                if (willOpen) fitToViewport(hint);
                hint.classList.toggle('open', willOpen);
            });
        });

        document.addEventListener('click', function (e) {
            if (!e.target.closest('.info-hint')) closeAll(null);
        });

        document.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') closeAll(null);
        });

        window.addEventListener('scroll', function () {
            if (window.innerWidth <= 640) closeAll(null);
        }, { passive: true });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
