(function () {
    'use strict';

    if (window.__jfXrayLoaded) return;
    window.__jfXrayLoaded = true;

    const STYLE_ID = 'jf-xray-style';
    const ROOT_ID = 'jf-xray-root';
    let pauseTimer = null;
    let activeController = null;
    let showAllCast = false;
    let lastData = null;
    let lastItemId = null;
    let lastTicks = 0;
    let isRefreshing = false;
    let refreshFlashTimer = null;
    let refreshController = null;
    const boundVideos = new WeakSet();

    function ensureStyle() {
        if (document.getElementById(STYLE_ID)) return;
        const style = document.createElement('style');
        style.id = STYLE_ID;
        style.textContent = `
            #${ROOT_ID} {
                position: fixed;
                inset: 0;
                z-index: 90;
                pointer-events: none;
                cursor: pointer;
                background:
                    linear-gradient(90deg, rgba(6, 8, 12, 0.88) 0%, rgba(6, 8, 12, 0.55) 30%, rgba(6, 8, 12, 0.20) 55%, rgba(6, 8, 12, 0.0) 70%),
                    linear-gradient(270deg, rgba(6, 8, 12, 0.80) 0%, rgba(6, 8, 12, 0.45) 30%, rgba(6, 8, 12, 0.0) 60%),
                    linear-gradient(0deg, rgba(6, 8, 12, 0.85) 0%, rgba(6, 8, 12, 0.0) 28%),
                    linear-gradient(180deg, rgba(6, 8, 12, 0.55) 0%, rgba(6, 8, 12, 0.0) 22%);
                opacity: 0;
                visibility: hidden;
                transition: opacity 0.22s ease, visibility 0.22s ease;
                font-family: "Amazon Ember", -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
                color: #ffffff;
            }
            #${ROOT_ID}.visible {
                opacity: 1;
                visibility: visible;
                pointer-events: auto;
            }
            /* B-Ray aktifken Jellyfin bildirimlerini gizle */
            html.bray-on .osdMediaStatus,
            html.bray-on .upNextContainer,
            html.bray-on .osdPoster {
                opacity: 0 !important;
                visibility: hidden !important;
                pointer-events: none !important;
            }
            /* Jellyfin üst barı (geri oku, başlık, SyncPlay, Cast): sadece üst bölgede hover'da açılır */
            html.bray-on .osdHeader,
            html.bray-on .skinHeader.osdHeader {
                transition: opacity 0.2s ease, visibility 0.2s ease !important;
                z-index: 95 !important;
            }
            html.bray-on:not(.bray-top-hover) .osdHeader,
            html.bray-on:not(.bray-top-hover) .skinHeader.osdHeader {
                opacity: 0 !important;
                visibility: hidden !important;
                pointer-events: none !important;
            }
            html.bray-on.bray-top-hover .osdHeader,
            html.bray-on.bray-top-hover .skinHeader.osdHeader,
            html.bray-on.bray-top-hover .osdHeader.osdHeader-hidden,
            html.bray-on.bray-top-hover .skinHeader.osdHeader.osdHeader-hidden {
                opacity: 1 !important;
                visibility: visible !important;
                pointer-events: auto !important;
                transform: none !important;
            }
            /* Jellyfin'in kendi alt barı (Abyss CSS + Trickplay + ilerletme): sadece alt bölgede hover'da açılır */
            html.bray-on .videoOsdBottom {
                transition: opacity 0.2s ease, visibility 0.2s ease !important;
                z-index: 95 !important;
            }
            html.bray-on:not(.bray-osd-hover) .videoOsdBottom {
                opacity: 0 !important;
                visibility: hidden !important;
                pointer-events: none !important;
            }
            html.bray-on.bray-osd-hover .videoOsdBottom,
            html.bray-on.bray-osd-hover .videoOsdBottom.videoOsdBottom-hidden,
            html.bray-on.bray-osd-hover .videoOsdBottom-maincontrols,
            html.bray-on.bray-osd-hover .btnVideoOsdSettings {
                opacity: 1 !important;
                visibility: visible !important;
                pointer-events: auto !important;
                transform: none !important;
            }
            /* Trickplay önizleme balonu ve altyazı/ses/ayar menüleri en üstte kalsın */
            html.bray-on .sliderBubble,
            html.bray-on .dialogContainer,
            html.bray-on .actionSheet,
            html.bray-on .focuscontainer-dialog,
            html.bray-on .dialog,
            html.bray-on [role="dialog"],
            html.bray-on [role="alertdialog"],
            html.bray-on [aria-modal="true"],
            html.bray-on .playerStats,
            html.bray-on .subtitleSyncContainer,
            html.bray-on .modal,
            html.bray-on .popup,
            html.bray-on .contextMenu,
            html.bray-on .mainDrawer.mainDrawer-open,
            html.bray-on dialog[open] {
                z-index: 99999 !important;
            }
            html.bray-on .dialogBackdrop,
            html.bray-on .dialogBackdropOpened {
                z-index: 99998 !important;
            }
            html.bray-menu-open #${ROOT_ID},
            html.bray-menu-open #${ROOT_ID}.visible,
            html.bray-menu-open #${ROOT_ID} * {
                pointer-events: none !important;
            }
            html.bray-menu-open #${ROOT_ID}.visible {
                opacity: 0.6 !important;
            }
            @media (pointer: coarse) {
                html.bray-on:not(.__bray-never) .osdHeader,
                html.bray-on:not(.__bray-never) .osdHeader.osdHeader-hidden,
                html.bray-on:not(.__bray-never) .skinHeader.osdHeader,
                html.bray-on:not(.__bray-never) .skinHeader.osdHeader.osdHeader-hidden,
                html.bray-on:not(.__bray-never) .videoOsdBottom,
                html.bray-on:not(.__bray-never) .videoOsdBottom.videoOsdBottom-hidden,
                html.bray-on:not(.__bray-never) .videoOsdBottom-maincontrols,
                html.bray-on:not(.__bray-never) .btnVideoOsdSettings {
                    opacity: 1 !important;
                    visibility: visible !important;
                    pointer-events: auto !important;
                    transform: none !important;
                }
            }
            html.bray-on, html.bray-on body, html.bray-on video { cursor: default; }
            #${ROOT_ID} .bray-col {
                position: absolute;
                left: 34px;
                top: 66px;
                bottom: 96px;
                width: 268px;
                display: flex;
                flex-direction: column;
                pointer-events: auto;
            }
            #${ROOT_ID} .bray-header {
                display: flex;
                align-items: baseline;
                gap: 12px;
                margin-bottom: 10px;
                user-select: none;
            }
            #${ROOT_ID} .bray-brand {
                font-size: 18px;
                font-weight: 800;
                letter-spacing: -0.02em;
                color: #ffffff;
                text-shadow: 0 1px 6px rgba(0, 0, 0, 0.65);
            }
            #${ROOT_ID} .bray-all-btn {
                background: none;
                border: none;
                padding: 0;
                color: rgba(255, 255, 255, 0.85);
                font-size: 12.5px;
                font-weight: 600;
                cursor: pointer;
                display: inline-flex;
                align-items: center;
                gap: 3px;
                text-shadow: 0 1px 4px rgba(0, 0, 0, 0.65);
            }
            #${ROOT_ID} .bray-all-btn:hover {
                color: #ffffff;
            }
            @keyframes bray-spin {
                from { transform: rotate(0deg); }
                to { transform: rotate(360deg); }
            }
            #${ROOT_ID} .bray-refresh-btn {
                background: none;
                border: none;
                padding: 2px 4px;
                margin-left: auto;
                color: rgba(255, 255, 255, 0.70);
                font-size: 11.5px;
                font-weight: 600;
                cursor: pointer;
                display: inline-flex;
                align-items: center;
                gap: 4px;
                border-radius: 4px;
                transition: color 0.15s ease, background 0.15s ease;
            }
            #${ROOT_ID} .bray-refresh-btn:hover:not(:disabled) {
                color: #ffffff;
                background: rgba(255, 255, 255, 0.10);
            }
            #${ROOT_ID} .bray-refresh-btn:disabled {
                cursor: default;
                opacity: 0.85;
            }
            #${ROOT_ID} .bray-refresh-btn.spinning svg {
                animation: bray-spin 0.8s linear infinite;
            }
            #${ROOT_ID} .bray-refresh-btn.done {
                color: #4ade80;
            }
            #${ROOT_ID} .bray-refresh-btn.cooldown {
                color: rgba(255, 210, 120, 0.9);
            }
            #${ROOT_ID} .bray-list {
                display: flex;
                flex-direction: column;
                gap: 4px;
                overflow-y: auto;
                scrollbar-width: none;
            }
            #${ROOT_ID} .bray-list::-webkit-scrollbar {
                display: none;
            }
            #${ROOT_ID} .bray-tile {
                display: flex;
                align-items: center;
                gap: 10px;
                height: 50px;
                flex-shrink: 0;
                background: rgba(24, 27, 34, 0.78);
                backdrop-filter: blur(10px);
                -webkit-backdrop-filter: blur(10px);
                border-radius: 3px;
                overflow: hidden;
                text-decoration: none;
                color: #ffffff;
                padding-right: 10px;
                transition: background 0.14s ease;
            }
            #${ROOT_ID} .bray-tile:hover {
                background: rgba(45, 50, 62, 0.90);
            }
            #${ROOT_ID} .bray-thumb {
                width: 44px;
                height: 50px;
                object-fit: cover;
                object-position: top center;
                background: rgba(255, 255, 255, 0.08);
                flex-shrink: 0;
            }
            #${ROOT_ID} .bray-music-icon {
                width: 44px;
                height: 50px;
                display: flex;
                align-items: center;
                justify-content: center;
                background: rgba(255, 255, 255, 0.09);
                flex-shrink: 0;
                color: rgba(255, 255, 255, 0.85);
            }
            #${ROOT_ID} .bray-info {
                flex: 1;
                min-width: 0;
            }
            #${ROOT_ID} .bray-primary {
                font-size: 12.5px;
                font-weight: 600;
                color: #ffffff;
                white-space: nowrap;
                overflow: hidden;
                text-overflow: ellipsis;
                line-height: 1.25;
            }
            #${ROOT_ID} .bray-secondary {
                font-size: 11.5px;
                color: rgba(255, 255, 255, 0.65);
                white-space: nowrap;
                overflow: hidden;
                text-overflow: ellipsis;
                line-height: 1.25;
                margin-top: 1px;
            }
            #${ROOT_ID} .bray-right {
                position: absolute;
                right: 34px;
                top: 66px;
                max-width: 340px;
                text-align: right;
                pointer-events: none;
            }
            #${ROOT_ID} .bray-right-logo {
                max-height: 48px;
                max-width: 210px;
                object-fit: contain;
                margin-bottom: 6px;
                filter: drop-shadow(0 2px 8px rgba(0, 0, 0, 0.8));
            }
            @media (max-width: 1024px) {
                #${ROOT_ID} .bray-right {
                    max-width: 260px;
                }
            }
            #${ROOT_ID} .bray-right-series {
                font-size: 13px;
                font-weight: 600;
                color: rgba(255, 255, 255, 0.72);
                letter-spacing: 0.02em;
                text-shadow: 0 1px 6px rgba(0, 0, 0, 0.75);
            }
            #${ROOT_ID} .bray-right-title {
                font-size: 22px;
                font-weight: 700;
                color: #ffffff;
                line-height: 1.2;
                margin-top: 3px;
                text-shadow: 0 2px 10px rgba(0, 0, 0, 0.8);
            }
            #${ROOT_ID} .bray-right-overview {
                font-size: 13px;
                line-height: 1.45;
                color: rgba(255, 255, 255, 0.82);
                margin-top: 8px;
                text-shadow: 0 1px 8px rgba(0, 0, 0, 0.85);
                display: -webkit-box;
                -webkit-line-clamp: 5;
                -webkit-box-orient: vertical;
                overflow: hidden;
            }
            #${ROOT_ID} .bray-collector {
                position: absolute;
                right: 34px;
                bottom: 138px;
                display: inline-flex;
                align-items: center;
                pointer-events: auto;
                cursor: pointer;
                opacity: 0.96;
                filter: drop-shadow(0 14px 28px rgba(0, 0, 0, 0.76));
            }
            #${ROOT_ID} .bray-sleeve-wrap {
                position: relative;
                width: 224px;
                height: 186px;
            }
            #${ROOT_ID} .bray-collector.bray-no-disc .bray-sleeve-wrap {
                width: 124px;
            }
            #${ROOT_ID} .bray-sleeve-disc {
                position: absolute;
                left: 56px;
                top: 9px;
                width: 168px;
                height: 168px;
                object-fit: contain;
                z-index: 1;
                will-change: transform, scale;
                animation: bray-disc-spin 34s linear infinite;
                transition: left 0.45s cubic-bezier(0.22, 1, 0.36, 1), top 0.45s cubic-bezier(0.22, 1, 0.36, 1), scale 0.45s cubic-bezier(0.22, 1, 0.36, 1), filter 0.45s ease;
                filter: drop-shadow(0 6px 14px rgba(0, 0, 0, 0.65));
            }
            #${ROOT_ID} .bray-collector.bray-no-disc .bray-sleeve-disc {
                display: none;
            }
            #${ROOT_ID} .bray-sleeve-poster {
                position: relative;
                width: 124px;
                height: 186px;
                object-fit: cover;
                border-radius: 7px;
                z-index: 2;
                border: 1px solid rgba(255, 255, 255, 0.16);
                box-shadow: 4px 0 18px rgba(0, 0, 0, 0.62);
                background: #111;
                will-change: transform;
                transition: transform 0.45s cubic-bezier(0.22, 1, 0.36, 1), opacity 0.45s ease, box-shadow 0.45s ease;
            }
            #${ROOT_ID} .bray-collector.bray-disc-front .bray-sleeve-disc {
                z-index: 3;
                left: 56px;
                top: 9px;
                scale: 1.04;
                filter: drop-shadow(0 12px 26px rgba(0, 0, 0, 0.85));
            }
            #${ROOT_ID} .bray-collector.bray-disc-front .bray-sleeve-poster {
                opacity: 1;
                transform: translateX(0);
                box-shadow: 4px 0 18px rgba(0, 0, 0, 0.62);
            }
            #${ROOT_ID} .bray-collector.bray-hovered .bray-sleeve-poster {
                transform: translateX(-118px);
                box-shadow: 6px 0 22px rgba(0, 0, 0, 0.72);
            }
            #${ROOT_ID} .bray-collector.bray-hovered .bray-sleeve-disc {
                scale: 1.05;
                filter: drop-shadow(0 12px 26px rgba(0, 0, 0, 0.85));
            }
            #${ROOT_ID} .bray-collector.bray-no-poster .bray-sleeve-poster {
                display: none;
            }
            #${ROOT_ID} .bray-collector.bray-no-poster .bray-sleeve-wrap {
                width: 168px;
                height: 168px;
            }
            #${ROOT_ID} .bray-collector.bray-no-poster .bray-sleeve-disc {
                left: 0;
                top: 0;
                right: auto;
            }
            #${ROOT_ID} .bray-collector.bray-no-poster.bray-no-disc {
                display: none;
            }
            @keyframes bray-disc-spin {
                from { transform: rotate(0deg); }
                to { transform: rotate(360deg); }
            }
            @media (prefers-reduced-motion: reduce) {
                #${ROOT_ID} .bray-sleeve-disc {
                    animation: none;
                }
            }
            @media (max-width: 720px) {
                #${ROOT_ID} .bray-right,
                #${ROOT_ID} .bray-collector {
                    display: none;
                }
            }
            @media (max-height: 580px) {
                #${ROOT_ID} .bray-collector {
                    display: none;
                }
            }
            @media (min-width: 1200px) {
                #${ROOT_ID} .bray-col {
                    left: 44px;
                    top: 76px;
                    width: 340px;
                }
                #${ROOT_ID} .bray-brand {
                    font-size: 22px;
                }
                #${ROOT_ID} .bray-all-btn {
                    font-size: 14px;
                }
                #${ROOT_ID} .bray-tile {
                    height: 64px;
                    gap: 12px;
                }
                #${ROOT_ID} .bray-thumb,
                #${ROOT_ID} .bray-music-icon {
                    width: 54px;
                    height: 64px;
                }
                #${ROOT_ID} .bray-primary {
                    font-size: 14px;
                }
                #${ROOT_ID} .bray-secondary {
                    font-size: 12.5px;
                }
                #${ROOT_ID} .bray-right {
                    right: 44px;
                    top: 72px;
                    max-width: 520px;
                }
                #${ROOT_ID} .bray-right-logo {
                    max-height: 76px;
                    max-width: 300px;
                    object-fit: contain;
                    margin-bottom: 8px;
                    filter: drop-shadow(0 2px 10px rgba(0, 0, 0, 0.85));
                }
                #${ROOT_ID} .bray-right-series {
                    font-size: 16px;
                }
                #${ROOT_ID} .bray-right-title {
                    font-size: 30px;
                }
                #${ROOT_ID} .bray-right-overview {
                    font-size: 16px;
                    line-height: 1.5;
                    margin-top: 10px;
                }
                #${ROOT_ID} .bray-collector {
                    right: 44px;
                    bottom: 152px;
                }
                #${ROOT_ID} .bray-sleeve-wrap {
                    width: 318px;
                    height: 264px;
                }
                #${ROOT_ID} .bray-collector.bray-no-disc .bray-sleeve-wrap {
                    width: 176px;
                }
                #${ROOT_ID} .bray-sleeve-disc {
                    left: 82px;
                    top: 14px;
                    width: 236px;
                    height: 236px;
                }
                #${ROOT_ID} .bray-collector.bray-disc-front .bray-sleeve-disc {
                    left: 82px;
                    top: 14px;
                    scale: 1.04;
                }
                #${ROOT_ID} .bray-collector.bray-disc-front .bray-sleeve-poster {
                    transform: translateX(0);
                }
                #${ROOT_ID} .bray-collector.bray-hovered .bray-sleeve-poster {
                    transform: translateX(-172px);
                }
                #${ROOT_ID} .bray-sleeve-poster {
                    width: 176px;
                    height: 264px;
                    border-radius: 9px;
                }
                #${ROOT_ID} .bray-collector.bray-no-poster .bray-sleeve-wrap {
                    width: 236px;
                    height: 236px;
                }
                #${ROOT_ID} .bray-collector.bray-no-poster .bray-sleeve-disc {
                    left: 0;
                    top: 0;
                }
            }
        `;
        document.head.appendChild(style);
    }

    function getRoot() {
        ensureStyle();
        let el = document.getElementById(ROOT_ID);
        if (!el) {
            el = document.createElement('div');
            el.id = ROOT_ID;
            document.body.appendChild(el);
        }
        return el;
    }

    let osdHoverTimer = null;
    let topHoverTimer = null;
    let isDraggingOsd = false;

    function isElInDomVisible(el) {
        if (!el || !el.isConnected) return false;
        if (el.classList.contains('hide') || el.closest('.hide')) return false;
        const st = getComputedStyle(el);
        return st.display !== 'none' && el.getClientRects().length > 0;
    }

    function isPlayerVideo(v) {
        if (!v || !v.isConnected) return false;
        if (v.closest('.backgroundContainer, .backdropContainer, .themeVideo, [data-theme-video], .page.hide, .hide')) return false;
        const src = String(v.currentSrc || v.src || '');
        if (!src && v.readyState === 0) return false;
        if (!isElInDomVisible(v)) return false;
        return !!(v.closest('.videoPlayerContainer, .htmlVideoPlayer') || /\/[Vv]ideos\//.test(src));
    }

    function currentVideo() {
        const videos = document.querySelectorAll('video');
        for (let i = 0; i < videos.length; i++) {
            if (isPlayerVideo(videos[i])) return videos[i];
        }
        return null;
    }

    function chromeHtml() {
        return '';
    }

    function isEditableElement(el) {
        if (!el || !el.tagName) return false;
        if (el.closest && el.closest('#' + ROOT_ID)) return false;
        const tag = el.tagName.toUpperCase();
        if (tag === 'INPUT') {
            const nonText = /^(range|checkbox|radio|button|submit|reset|file|image|color|hidden)$/i;
            if (nonText.test(el.type || '')) return false;
            return !el.disabled && !el.readOnly;
        }
        if (tag === 'TEXTAREA' || tag === 'SELECT') {
            return !el.disabled && !el.readOnly;
        }
        return !!el.isContentEditable;
    }

    function hasOpenMenu() {
        if (isEditableElement(document.activeElement)) return true;

        const els = document.querySelectorAll(
            '.actionSheet, .dialogContainer .dialog, .dialog, .focuscontainer-dialog, .dialogBackdropOpened, ' +
            '[role="dialog"], [role="alertdialog"], [aria-modal="true"], .playerStats, .subtitleSyncContainer, ' +
            '.modal, .popup, .contextMenu, .mainDrawer.mainDrawer-open, dialog[open]'
        );
        for (let i = 0; i < els.length; i++) {
            const el = els[i];
            if (el.closest && (el.closest('#' + ROOT_ID) || el.closest('.page.hide, [aria-hidden="true"]'))) continue;
            const st = getComputedStyle(el);
            if (isElInDomVisible(el) && st.visibility !== 'hidden' && st.pointerEvents !== 'none' && parseFloat(st.opacity) > 0) return true;
        }
        return false;
    }

    function syncMenuState() {
        if (!document.documentElement.classList.contains('bray-on')) {
            document.documentElement.classList.remove('bray-menu-open');
            return;
        }
        if (hasOpenMenu()) {
            document.documentElement.classList.add('bray-menu-open');
        } else {
            document.documentElement.classList.remove('bray-menu-open');
        }
    }

    function setOsdHover(active) {
        if (osdHoverTimer) {
            clearTimeout(osdHoverTimer);
            osdHoverTimer = null;
        }
        if (active) {
            document.documentElement.classList.add('bray-osd-hover');
        } else {
            osdHoverTimer = setTimeout(function () {
                if (!isDraggingOsd && !hasOpenMenu()) {
                    document.documentElement.classList.remove('bray-osd-hover');
                }
            }, 260);
        }
    }

    function setTopHover(active) {
        if (topHoverTimer) {
            clearTimeout(topHoverTimer);
            topHoverTimer = null;
        }
        if (active) {
            document.documentElement.classList.add('bray-top-hover');
        } else {
            topHoverTimer = setTimeout(function () {
                if (!hasOpenMenu()) {
                    document.documentElement.classList.remove('bray-top-hover');
                }
            }, 260);
        }
    }

    function onPointerMove(e) {
        if (!document.documentElement.classList.contains('bray-on')) return;
        const nearBottom = e.clientY >= window.innerHeight - 150;
        const nearTop = e.clientY <= 90;
        const overBottom = e.target && e.target.closest && !!e.target.closest('.videoOsdBottom, .actionSheet, .dialogContainer, .sliderBubble');
        const overTop = e.target && e.target.closest && !!e.target.closest('.osdHeader, .skinHeader.osdHeader');
        const menuOpen = document.documentElement.classList.contains('bray-menu-open');

        if (nearBottom || overBottom || isDraggingOsd || menuOpen) {
            setOsdHover(true);
        } else {
            setOsdHover(false);
        }

        if (nearTop || overTop || menuOpen) {
            setTopHover(true);
        } else {
            setTopHover(false);
        }
    }

    document.addEventListener('pointermove', onPointerMove, { passive: true });
    document.addEventListener('focusin', syncMenuState, { capture: true, passive: true });
    document.addEventListener('focusout', function () { setTimeout(syncMenuState, 0); }, { capture: true, passive: true });
    document.addEventListener('keydown', function (e) {
        if (e && e.key === 'Escape') {
            setTimeout(syncMenuState, 50);
        }
        syncMenuState();
        if (!document.documentElement.classList.contains('bray-on') || hasOpenMenu()) return;
        if (e.key === 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            if (showAllCast && lastData) {
                showAllCast = false;
                renderOverlay(lastData);
            } else {
                mpvDismissed = true;
                hideOverlay();
            }
            return;
        }
        if ((e.key === ' ' || e.code === 'Space') && document.activeElement && document.activeElement.closest && document.activeElement.closest('#' + ROOT_ID)) {
            e.preventDefault();
            document.activeElement.blur();
        }
    }, true);
    document.addEventListener('pointerdown', function (e) {
        syncMenuState();
        if (!document.documentElement.classList.contains('bray-on')) return;
        if (e.target && e.target.closest && e.target.closest('.videoOsdBottom')) {
            isDraggingOsd = true;
            setOsdHover(true);
        }
    }, true);
    function clearDraggingOsd(e) {
        if (isDraggingOsd) {
            isDraggingOsd = false;
            if (document.documentElement.classList.contains('bray-on')) {
                const nearBottom = e && typeof e.clientY === 'number' && e.clientY >= window.innerHeight - 150;
                const overBottom = e && e.target && e.target.closest && !!e.target.closest('.videoOsdBottom, .actionSheet, .dialogContainer, .sliderBubble');
                if (!nearBottom && !overBottom) {
                    setOsdHover(false);
                }
            }
        }
    }
    document.addEventListener('pointerup', clearDraggingOsd, true);
    document.addEventListener('pointercancel', clearDraggingOsd, true);
    window.addEventListener('blur', clearDraggingOsd);

    function showRoot(root) {
        root.classList.add('visible');
        document.documentElement.classList.add('bray-on');
    }

    function bindRootInteractions(root) {
        root.querySelectorAll('.bray-col, .bray-tile, .bray-all-btn').forEach(function (n) {
            n.addEventListener('click', function (e) { e.stopPropagation(); });
        });
    }

    function hideOverlay() {
        document.documentElement.classList.remove('bray-on');
        document.documentElement.classList.remove('bray-osd-hover');
        document.documentElement.classList.remove('bray-top-hover');
        document.documentElement.classList.remove('bray-menu-open');
        isDraggingOsd = false;
        sleeveHovered = false;
        discInFront = false;
        if (osdHoverTimer) {
            clearTimeout(osdHoverTimer);
            osdHoverTimer = null;
        }
        if (topHoverTimer) {
            clearTimeout(topHoverTimer);
            topHoverTimer = null;
        }
        if (pauseTimer) {
            clearTimeout(pauseTimer);
            pauseTimer = null;
        }
        lastMpvPaused = false;
        lastTicks = 0;
        lastItemId = null;
        lastArtItemId = '';
        lastData = null;
        isRefreshing = false;
        if (refreshFlashTimer) {
            clearTimeout(refreshFlashTimer);
            refreshFlashTimer = null;
        }
        if (refreshController) {
            refreshController.abort();
            refreshController = null;
        }
        if (activeController) {
            activeController.abort();
            activeController = null;
        }
        const el = document.getElementById(ROOT_ID);
        if (el) el.classList.remove('visible');
    }

    function esc(str) {
        return String(str == null ? '' : str)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function safeHttpUrl(url) {
        if (!url || typeof url !== 'string') return '';
        const trimmed = url.trim();
        if (/[\u0000-\u001f\u007f]/.test(trimmed)) return '';
        if (trimmed.indexOf('/') === 0 && trimmed.indexOf('//') !== 0 && trimmed.charAt(1) !== '\\') return trimmed;
        return /^https?:\/\//i.test(trimmed) ? trimmed : '';
    }

    function isExternalActorId(id) {
        return typeof id === 'string' &&
               (id.indexOf('tvmaze-') === 0 || id.indexOf('tmdb-') === 0 || id.indexOf('anilist-') === 0);
    }

    function actorImg(actor) {
        if (actor && actor.id && window.ApiClient) {
            if (isExternalActorId(actor.id)) {
                return window.ApiClient.getUrl('XRay/Portrait/' + encodeURIComponent(actor.id));
            }
            return window.ApiClient.getImageUrl(actor.id, { type: 'Primary', maxWidth: 160 });
        }
        return (actor && actor.image_url) || '';
    }

    function renderActorTile(actor) {
        if (!actor) return '';
        const img = safeHttpUrl(actorImg(actor));
        const fb = isExternalActorId(actor.id) && actor.image_url ? safeHttpUrl(actor.image_url) : '';
        const href = !actor.id || isExternalActorId(actor.id)
            ? `#!/search.html?query=${encodeURIComponent(actor.name || '')}`
            : `#!/details?id=${encodeURIComponent(actor.id)}`;
        return `
            <a class="bray-tile" href="${esc(href)}">
                <img class="bray-thumb" referrerpolicy="no-referrer" src="${esc(img)}" ${fb ? `data-fb="${esc(fb)}"` : ''} alt="">
                <div class="bray-info">
                    <div class="bray-primary">${esc(actor.name)}</div>
                    ${actor.character ? `<div class="bray-secondary">${esc(actor.character)}</div>` : ''}
                </div>
            </a>
        `;
    }

    function renderMusicTile(music) {
        if (!music || !music.title) return '';
        const url = safeHttpUrl(music.shazam_url);
        const cover = safeHttpUrl(music.cover_url);
        const thumb = cover
            ? `<img class="bray-thumb" referrerpolicy="no-referrer" src="${esc(cover)}" alt="">`
            : `<div class="bray-music-icon"><svg width="18" height="18" viewBox="0 0 24 24" fill="currentColor"><path d="M12 3v10.55c-.59-.34-1.27-.55-2-.55-2.21 0-4 1.79-4 4s1.79 4 4 4 4-1.79 4-4V7h4V3h-6z"/></svg></div>`;
        const tag = url ? 'a' : 'div';
        const attrs = url ? `href="${esc(url)}" target="_blank" rel="noopener noreferrer"` : '';
        return `
            <${tag} class="bray-tile" ${attrs}>
                ${thumb}
                <div class="bray-info">
                    <div class="bray-primary">${esc(music.title)}</div>
                    ${music.artist ? `<div class="bray-secondary">${esc(music.artist)}</div>` : ''}
                </div>
            </${tag}>
        `;
    }

    const missingDiscIds = new Map();
    const missingPosterIds = new Map();
    const MISSING_ART_TTL_MS = 5 * 60 * 1000;
    function isArtMissing(map, id) {
        const exp = map.get(id);
        if (!exp) return false;
        if (Date.now() > exp) { map.delete(id); return false; }
        return true;
    }
    function markArtMissing(map, id) {
        if (!id) return;
        if (map.size > 500) map.clear();
        map.set(id, Date.now() + MISSING_ART_TTL_MS);
    }
    const discSpinEpoch = Date.now();
    let lastArtItemId = '';
    let discInFront = false;
    let sleeveHovered = false;

    function collectorHtml(itemId, fallbackId) {
        if (!window.ApiClient) return '';
        const targetId = itemId || fallbackId || '';
        if (!targetId) return '';
        const skipPoster = isArtMissing(missingPosterIds, targetId);
        const skipDisc = isArtMissing(missingDiscIds, targetId);
        if (skipPoster && skipDisc) return '';
        const posterUrl = skipPoster ? '' : safeHttpUrl(window.ApiClient.getImageUrl(targetId, { type: 'Primary', maxWidth: 320 }));
        const discUrl = skipDisc ? '' : safeHttpUrl(window.ApiClient.getImageUrl(targetId, { type: 'Disc', maxWidth: 400 }));
        if (!posterUrl && !discUrl) return '';
        const classes = ['bray-collector'];
        if (!discUrl) classes.push('bray-no-disc');
        if (!posterUrl) classes.push('bray-no-poster');
        if (discInFront && discUrl && posterUrl) classes.push('bray-disc-front');
        if (sleeveHovered && discUrl && posterUrl) classes.push('bray-hovered');
        const elapsedSec = ((Date.now() - discSpinEpoch) / 1000) % 34;
        const delayStyle = ` style="animation-delay:-${elapsedSec.toFixed(2)}s"`;
        return `
            <div class="${classes.join(' ')}" data-bray-art-id="${esc(targetId)}">
                <div class="bray-sleeve-wrap">
                    ${discUrl ? `<img class="bray-sleeve-disc" src="${esc(discUrl)}" alt=""${delayStyle}>` : ''}
                    ${posterUrl ? `<img class="bray-sleeve-poster" src="${esc(posterUrl)}" alt="">` : ''}
                </div>
            </div>
        `;
    }

    function bindCollectorFallbacks(root) {
        const col = root.querySelector('.bray-collector');
        if (!col) return;
        const artId = col.getAttribute('data-bray-art-id') || '';
        const discImg = col.querySelector('.bray-sleeve-disc');
        if (discImg) {
            discImg.addEventListener('error', function () {
                markArtMissing(missingDiscIds, artId);
                col.classList.add('bray-no-disc');
            });
        } else {
            col.classList.add('bray-no-disc');
        }
        const posterImg = col.querySelector('.bray-sleeve-poster');
        if (posterImg) {
            posterImg.addEventListener('error', function () {
                markArtMissing(missingPosterIds, artId);
                col.classList.add('bray-no-poster');
            });
        } else {
            col.classList.add('bray-no-poster');
        }
        col.addEventListener('mouseenter', function () {
            if (col.classList.contains('bray-no-disc') || col.classList.contains('bray-no-poster')) return;
            sleeveHovered = true;
            col.classList.add('bray-hovered');
        });
        col.addEventListener('mouseleave', function () {
            if (!sleeveHovered) return;
            sleeveHovered = false;
            if (!col.classList.contains('bray-no-disc') && !col.classList.contains('bray-no-poster')) {
                discInFront = !discInFront;
                col.classList.toggle('bray-disc-front', discInFront);
            }
            col.classList.remove('bray-hovered');
        });
        col.addEventListener('click', function (e) {
            e.stopPropagation();
            if (col.classList.contains('bray-no-disc') || col.classList.contains('bray-no-poster')) return;
            if (sleeveHovered) {
                sleeveHovered = false;
                discInFront = !discInFront;
                col.classList.toggle('bray-disc-front', discInFront);
                col.classList.remove('bray-hovered');
            } else {
                sleeveHovered = true;
                col.classList.add('bray-hovered');
            }
        });
    }

    function renderLoading(np) {
        const root = getRoot();
        const itemName = np && np.Name ? np.Name : '';
        const seriesName = np && np.SeriesName ? np.SeriesName : '';
        const overview = np && np.Overview ? np.Overview : '';
        const epLabel = (np && np.Type === 'Episode' && np.ParentIndexNumber != null && np.IndexNumber != null)
            ? `S${String(np.ParentIndexNumber).padStart(2, '0')} · E${String(np.IndexNumber).padStart(2, '0')}`
            : '';
        const logoId = (np && (np.ParentLogoItemId || (np.ImageTags && np.ImageTags.Logo ? np.Id : null))) || '';
        const artItemId = (np && (np.SeriesId || np.Id)) || '';
        lastArtItemId = artItemId;
        const logoUrl = safeHttpUrl((logoId && window.ApiClient)
            ? window.ApiClient.getImageUrl(logoId, { type: 'Logo', maxWidth: 500 })
            : '');
        const rightMeta = logoUrl ? epLabel : [seriesName, epLabel].filter(Boolean).join(' • ');

        root.innerHTML = `
            <div class="bray-col">
                <div class="bray-header">
                    <span class="bray-brand">B-Ray</span>
                </div>
            </div>
            <div class="bray-right">
                ${logoUrl ? `<img class="bray-right-logo" src="${esc(logoUrl)}" alt="">` : ''}
                ${rightMeta ? `<div class="bray-right-series">${esc(rightMeta)}</div>` : ''}
                ${itemName ? `<div class="bray-right-title">${esc(itemName)}</div>` : ''}
                ${overview ? `<div class="bray-right-overview">${esc(overview)}</div>` : ''}
            </div>
            ${collectorHtml(artItemId, np && np.Id)}
            ${chromeHtml()}
        `;
        const logoImg0 = root.querySelector('.bray-right-logo');
        if (logoImg0) {
            logoImg0.addEventListener('error', function () { this.style.display = 'none'; });
        }
        bindCollectorFallbacks(root);
        bindRootInteractions(root);
        showRoot(root);
    }

    function renderOverlay(data) {
        if (!data || data.enabled === false) {
            hideOverlay();
            return;
        }
        const root = getRoot();
        const existingList = root.querySelector('.bray-list');
        const prevMode = root.dataset.brayMode || '';
        const nextMode = showAllCast ? 'all' : 'scene';
        const prevScrollTop = (existingList && prevMode === nextMode) ? existingList.scrollTop : 0;
        const activeInRoot = document.activeElement && document.activeElement.closest && document.activeElement.closest('#' + ROOT_ID);
        const focusWasAllBtn = !!(activeInRoot && document.activeElement.classList.contains('bray-all-btn'));
        lastData = data;
        root.dataset.brayMode = nextMode;
        const sceneActors = Array.isArray(data.actors) ? data.actors : [];
        const allCast = Array.isArray(data.all_cast) ? data.all_cast : [];
        const music = data.music;

        let tilesHtml = '';
        if (showAllCast) {
            tilesHtml = allCast.map(renderActorTile).join('');
            if (music && music.title) {
                tilesHtml += renderMusicTile(music);
            }
        } else {
            tilesHtml = sceneActors.map(renderActorTile).join('');
            if (music && music.title) {
                tilesHtml += renderMusicTile(music);
            }
        }

        const toggleLabel = showAllCast ? '&lsaquo; Back' : 'All &rsaquo;';
        const showToggle = allCast.length > 0;
        const logoUrl = safeHttpUrl((data.logo_item_id && window.ApiClient)
            ? window.ApiClient.getImageUrl(data.logo_item_id, { type: 'Logo', maxWidth: 500 })
            : '');
        const rightMeta = logoUrl
            ? (data.episode_label || '')
            : [data.series_name, data.episode_label].filter(Boolean).join(' • ');

        root.innerHTML = `
            <div class="bray-col">
                <div class="bray-header">
                    <span class="bray-brand">B-Ray</span>
                    ${showToggle ? `<button class="bray-all-btn" type="button">${toggleLabel}</button>` : ''}
                    <button class="bray-refresh-btn" type="button" title="Re-scan this second">
                        <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><path d="M21 12a9 9 0 1 1-2.64-6.36"/><polyline points="21 3 21 9 15 9"/></svg>
                        <span class="bray-refresh-txt"></span>
                    </button>
                </div>
                <div class="bray-list">
                    ${tilesHtml}
                </div>
            </div>
            <div class="bray-right">
                ${logoUrl ? `<img class="bray-right-logo" src="${esc(logoUrl)}" alt="">` : ''}
                ${rightMeta ? `<div class="bray-right-series">${esc(rightMeta)}</div>` : ''}
                ${data.item_name ? `<div class="bray-right-title">${esc(data.item_name)}</div>` : ''}
                ${data.overview ? `<div class="bray-right-overview">${esc(data.overview)}</div>` : ''}
            </div>
            ${collectorHtml(data.logo_item_id || (lastItemId && data.item_id && lastItemId.replace(/-/g, '').toLowerCase() === data.item_id.replace(/-/g, '').toLowerCase() ? lastArtItemId : '') || data.item_id, data.item_id)}
            ${chromeHtml()}
        `;
        const logoImg1 = root.querySelector('.bray-right-logo');
        if (logoImg1) {
            logoImg1.addEventListener('error', function () { this.style.display = 'none'; });
        }
        bindCollectorFallbacks(root);
        bindRootInteractions(root);

        const btn = root.querySelector('.bray-all-btn');
        if (btn) {
            btn.addEventListener('click', function (e) {
                e.stopPropagation();
                showAllCast = !showAllCast;
                if (lastData) renderOverlay(lastData);
            });
            if (focusWasAllBtn) {
                btn.focus({ preventScroll: true });
            }
        }
        const newList = root.querySelector('.bray-list');
        if (newList && prevScrollTop > 0) {
            newList.scrollTop = prevScrollTop;
        }

        const refreshBtn = root.querySelector('.bray-refresh-btn');
        if (refreshBtn) {
            if (isRefreshing) {
                refreshBtn.disabled = true;
                refreshBtn.classList.add('spinning');
                const rtxt = refreshBtn.querySelector('.bray-refresh-txt');
                if (rtxt) rtxt.textContent = 'Scanning...';
            }
            refreshBtn.addEventListener('click', function (e) {
                e.stopPropagation();
                triggerForceRefresh(refreshBtn);
            });
        }

        root.querySelectorAll('.bray-thumb').forEach(imgEl => {
            imgEl.addEventListener('error', function () {
                if (this.dataset.fb) {
                    const next = this.dataset.fb;
                    this.dataset.fb = '';
                    this.src = next;
                } else {
                    this.style.visibility = 'hidden';
                }
            });
            if (!imgEl.getAttribute('src')) {
                imgEl.style.visibility = 'hidden';
            }
        });

        root.querySelectorAll('.bray-tile').forEach(link => {
            link.addEventListener('click', function () {
                if (this.tagName !== 'A' || this.getAttribute('target') === '_blank') return;
                mpvDismissed = true;
                hideOverlay();
            });
        });

        showRoot(root);
    }

    async function triggerForceRefresh(btn) {
        if (isRefreshing || !window.ApiClient || !lastItemId) return;
        const video = currentVideo();
        if (!isPlayerPaused(video)) return;

        isRefreshing = true;
        if (refreshFlashTimer) { clearTimeout(refreshFlashTimer); refreshFlashTimer = null; }
        if (activeController) { activeController.abort(); activeController = null; }
        if (refreshController) { refreshController.abort(); }
        const ctrl = new AbortController();
        refreshController = ctrl;
        const timeoutId = setTimeout(function () {
            ctrl.abort();
        }, 90000);
        const reqItemId = lastItemId;
        const rawTicks = getPlayerTicks(video, null);
        const reqTicks = rawTicks != null ? rawTicks : lastTicks;
        const getBtn = function () { return document.querySelector(`#${ROOT_ID} .bray-refresh-btn`); };
        const initBtn = getBtn() || btn;
        initBtn.disabled = true;
        initBtn.classList.remove('done', 'cooldown');
        initBtn.classList.add('spinning');
        const initTxt = initBtn.querySelector('.bray-refresh-txt');
        if (initTxt) initTxt.textContent = 'Scanning...';

        try {
            const url = window.ApiClient.getUrl('XRay/Analyze', {
                itemId: reqItemId,
                positionTicks: reqTicks,
                force: true
            });
            const resp = await window.ApiClient.fetch({
                url: url,
                type: 'GET',
                signal: ctrl.signal
            });
            if (resp.status === 429) {
                if (refreshController !== ctrl) return;
                const curBtn = getBtn();
                if (curBtn) {
                    curBtn.classList.remove('spinning');
                    curBtn.classList.add('cooldown');
                    const curTxt = curBtn.querySelector('.bray-refresh-txt');
                    if (curTxt) curTxt.textContent = 'Wait...';
                    refreshFlashTimer = setTimeout(function () {
                        const b = getBtn();
                        if (!b) return;
                        b.classList.remove('cooldown');
                        const t = b.querySelector('.bray-refresh-txt');
                        if (t) t.textContent = '';
                        b.disabled = false;
                    }, 2000);
                }
                return;
            }
            if (!resp.ok) throw new Error('HTTP ' + resp.status);
            const data = await resp.json();

            if (refreshController !== ctrl) return;
            const curBtn = getBtn();
            const curTxt = curBtn ? curBtn.querySelector('.bray-refresh-txt') : null;
            const curVideo = currentVideo();
            const liveTicks = getPlayerTicks(curVideo, null);
            const sameSecond = liveTicks == null || Math.floor(liveTicks / 10000000) === Math.floor((reqTicks || 0) / 10000000);
            if ((video && curVideo !== video) || !isPlayerActive(curVideo) || !isPlayerPaused(curVideo) || lastItemId !== reqItemId || !sameSecond) {
                if (curBtn) {
                    curBtn.classList.remove('spinning');
                    if (curTxt) curTxt.textContent = '';
                    curBtn.disabled = false;
                }
                return;
            }

            if (data && data.cooldown_seconds > 0) {
                if (curBtn) {
                    curBtn.classList.remove('spinning');
                    curBtn.classList.add('cooldown');
                    if (curTxt) curTxt.textContent = data.cooldown_seconds + 's';
                    refreshFlashTimer = setTimeout(function () {
                        const b = getBtn();
                        if (!b) return;
                        b.classList.remove('cooldown');
                        const t = b.querySelector('.bray-refresh-txt');
                        if (t) t.textContent = '';
                        b.disabled = false;
                    }, 2000);
                }
                return;
            }

            if (data && data.enabled === false) {
                isRefreshing = false;
                refreshController = null;
                mpvDismissed = true;
                hideOverlay();
                return;
            }
            if (data && !data.error) {
                isRefreshing = false;
                refreshController = null;
                renderOverlay(data);
                const newBtn = getBtn();
                if (newBtn) {
                    newBtn.classList.remove('spinning');
                    newBtn.disabled = false;
                    newBtn.classList.add('done');
                    const ntxt = newBtn.querySelector('.bray-refresh-txt');
                    if (ntxt) ntxt.textContent = '✓';
                    refreshFlashTimer = setTimeout(function () {
                        const b = getBtn();
                        if (!b) return;
                        b.classList.remove('done');
                        const t = b.querySelector('.bray-refresh-txt');
                        if (t) t.textContent = '';
                    }, 1500);
                }
            } else if (curBtn) {
                curBtn.classList.remove('spinning');
                if (curTxt) curTxt.textContent = '';
                curBtn.disabled = false;
            }
        } catch (err) {
            if (refreshController !== ctrl) return;
            const curBtn = getBtn();
            if (curBtn) {
                curBtn.classList.remove('spinning');
                const curTxt = curBtn.querySelector('.bray-refresh-txt');
                if (curTxt) curTxt.textContent = '';
                curBtn.disabled = false;
            }
        } finally {
            clearTimeout(timeoutId);
            if (refreshController === ctrl) {
                refreshController = null;
                isRefreshing = false;
            }
        }
    }

    function getActiveNativeOsd() {
        const osds = document.querySelectorAll('.videoOsdBottom');
        for (let i = 0; i < osds.length; i++) {
            const o = osds[i];
            if (!o.closest('.page.hide, .hide') && getComputedStyle(o).display !== 'none' && o.querySelector('.btnPause')) return o;
        }
        return null;
    }

    function hasNativeOsd() {
        return !!getActiveNativeOsd();
    }

    function isPlayerActive(video) {
        if (video) return isPlayerVideo(video) && isElInDomVisible(video) && !video.ended;
        return hasNativeOsd();
    }

    function isOsdPaused() {
        const osd = getActiveNativeOsd();
        const btn = osd ? osd.querySelector('.btnPause') : document.querySelector('.videoOsdBottom .btnPause, .btnPause');
        if (!btn) return false;
        const icon = btn.querySelector('.material-icons, span');
        const cls = (icon ? icon.className : '') + ' ' + (btn.className || '');
        const txt = (icon ? icon.textContent : btn.textContent || '').trim();
        const aria = (btn.getAttribute('aria-label') || '').trim().toLowerCase();
        const title = (btn.getAttribute('title') || '').trim().toLowerCase();
        return cls.indexOf('play_arrow') !== -1 || txt === 'play_arrow' || aria === 'play' || aria === 'oynat' || title === 'play' || title === 'oynat';
    }

    function parseOsdPositionTicks() {
        const osd = getActiveNativeOsd();
        if (!osd) return null;
        const el = osd.querySelector('.osdPositionText');
        if (!el) return null;
        const raw = (el.textContent || '').trim().split('/')[0].trim();
        if (!/^\d+(?::\d{1,2}){1,2}$/.test(raw)) return null;
        const parts = raw.split(':').map(Number);
        if (parts.length < 2 || parts.length > 3) return null;
        if (parts.slice(1).some(p => p >= 60)) return null;
        let sec = 0;
        if (parts.length === 3) sec = parts[0] * 3600 + parts[1] * 60 + parts[2];
        else sec = parts[0] * 60 + parts[1];
        return sec >= 0 ? sec * 10000000 : null;
    }

    function isPlayerPaused(video) {
        if (video) return video.paused && !video.ended;
        return hasNativeOsd() && isOsdPaused();
    }

    function getPlayerTicks(video, session) {
        if (video && Number.isFinite(video.currentTime) && video.currentTime >= 0) {
            return Math.floor(video.currentTime * 10000000);
        }
        const osdTicks = parseOsdPositionTicks();
        if (osdTicks != null) return osdTicks;
        if (session && session.PlayState && session.PlayState.PositionTicks != null) {
            const pt = Number(session.PlayState.PositionTicks);
            if (Number.isFinite(pt) && pt >= 0) return Math.floor(pt);
        }
        return null;
    }

    function ensureRootClick() {
        const root0 = getRoot();
        if (root0.dataset.brayClickBound) return;
        root0.dataset.brayClickBound = '1';
        root0.addEventListener('click', function () {
            if (hasOpenMenu()) return;
            const v = currentVideo();
            if (v && v.paused) {
                Promise.resolve(v.play()).catch(function () {});
                return;
            }
            if (!v && hasNativeOsd() && isOsdPaused()) {
                const osd = getActiveNativeOsd();
                const btn = osd ? osd.querySelector('.btnPause') : document.querySelector('.videoOsdBottom .btnPause, .btnPause');
                if (btn) btn.click();
            }
        });
    }

    async function analyzeCurrentPause(video) {
        if (!window.ApiClient || !isPlayerActive(video) || !isPlayerPaused(video)) return;

        if (activeController) {
            activeController.abort();
            activeController = null;
        }
        const ctrl = new AbortController();
        activeController = ctrl;
        const analyzeTimeoutId = setTimeout(function () {
            if (activeController === ctrl) ctrl.abort();
        }, 90000);
        let fallbackNp = null;

        try {
            let session = null;
            try {
                let sessions = await window.ApiClient.getSessions({
                    deviceId: window.ApiClient.deviceId()
                });
                session = Array.isArray(sessions)
                    ? sessions.find(s => s.NowPlayingItem && s.NowPlayingItem.Id && s.NowPlayingItem.MediaType === 'Video')
                    : null;

                if (!session && !video) {
                    const uid = window.ApiClient.getCurrentUserId ? window.ApiClient.getCurrentUserId() : null;
                    sessions = await window.ApiClient.getSessions();
                    if (Array.isArray(sessions)) {
                        session = sessions.find(s => s.NowPlayingItem && s.NowPlayingItem.Id && s.NowPlayingItem.MediaType === 'Video' && (!uid || s.UserId === uid))
                            || null;
                    }
                }
            } catch (e) {
                session = null;
            }

            if (ctrl.signal.aborted || ctrl !== activeController) return;

            let np = session ? session.NowPlayingItem : null;
            if (!np && video) {
                // Fallback for non-admin / post-restart sessions: extract item id from video URL
                const m = String(video.currentSrc || video.src || '').match(/\/[Vv]ideos\/([0-9a-fA-F-]{32,36})\//);
                if (!m) return;
                try {
                    np = await window.ApiClient.getItem(window.ApiClient.getCurrentUserId(), m[1]);
                } catch (e) {
                    return;
                }
                if (ctrl.signal.aborted || ctrl !== activeController) return;
                if (!np || !np.Id) return;
            }
            if (!np || !np.Id) {
                if (!video) lastMpvPaused = false;
                return;
            }
            if (!isPlayerActive(video) || !isPlayerPaused(video)) return;

            const itemId = np.Id;
            const rawTicks = getPlayerTicks(video, session);
            const ticks = rawTicks != null ? rawTicks : 0;
            const sameItem = lastItemId === itemId;
            const samePos = sameItem && Math.floor((lastTicks || 0) / 10000000) === Math.floor(ticks / 10000000);
            lastItemId = itemId;
            lastArtItemId = (np && (np.SeriesId || np.Id)) || '';
            lastTicks = ticks;

            if (np) {
                fallbackNp = {
                    enabled: true,
                    item_id: np.Id || '',
                    actors: [],
                    all_cast: [],
                    item_name: np.Name || '',
                    series_name: np.SeriesName || '',
                    episode_label: (np.Type === 'Episode' && np.ParentIndexNumber != null && np.IndexNumber != null)
                        ? `S${String(np.ParentIndexNumber).padStart(2, '0')} · E${String(np.IndexNumber).padStart(2, '0')}`
                        : '',
                    overview: np.Overview || '',
                    logo_item_id: np.ParentLogoItemId || (np.ImageTags && np.ImageTags.Logo ? np.Id : null) || ''
                };
            }

            if (!sameItem || !samePos) {
                if (!sameItem) showAllCast = false;
                lastData = null;
            }

            // 1) Stale-while-revalidate: show nearest cache (<30ms) first without flashing if disabled
            let needLive = true;
            let cachedSig = '';
            try {
                const cachedUrl = window.ApiClient.getUrl('XRay/Cached', {
                    itemId: itemId,
                    positionTicks: ticks
                });
                const cachedResp = await window.ApiClient.fetch({
                    url: cachedUrl,
                    type: 'GET',
                    signal: ctrl.signal
                });
                if (!cachedResp.ok) throw new Error('HTTP ' + cachedResp.status);
                const cachedData = await cachedResp.json();
                if (ctrl.signal.aborted || ctrl !== activeController) return;
                if (cachedData && cachedData.enabled === false) {
                    mpvDismissed = true;
                    hideOverlay();
                    return;
                }
                if (isPlayerActive(video) && isPlayerPaused(video) && cachedData) {
                    renderOverlay(cachedData);
                    cachedSig = JSON.stringify({
                        a: cachedData.actors || [],
                        m: cachedData.music || null,
                        ac: (cachedData.all_cast || []).length
                    });
                    if (cachedData.exact && cachedData.music_checked) {
                        needLive = false;
                    }
                }
            } catch (e) {
                if (e && e.name === 'AbortError') return;
                if (ctrl.signal.aborted || ctrl !== activeController) return;
            }

            if (!needLive || ctrl.signal.aborted || ctrl !== activeController || !isPlayerActive(video) || !isPlayerPaused(video)) return;
            if (!lastData) {
                renderLoading(np);
            }

            // 2) Live analyze exact second (no rounding) and refresh UI
            const url = window.ApiClient.getUrl('XRay/Analyze', {
                itemId: itemId,
                positionTicks: ticks
            });
            const resp = await window.ApiClient.fetch({
                url: url,
                type: 'GET',
                signal: ctrl.signal
            });
            if (resp.status === 429) {
                if (!lastData && isPlayerActive(video) && isPlayerPaused(video)) {
                    renderOverlay(fallbackNp || { enabled: true, actors: [], all_cast: [] });
                }
                return;
            }
            if (!resp.ok) throw new Error('HTTP ' + resp.status);
            const data = await resp.json();
            if (ctrl.signal.aborted || ctrl !== activeController) return;
            if (data && data.enabled === false) {
                mpvDismissed = true;
                hideOverlay();
                return;
            }
            if (!data || data.error) {
                if (!lastData && isPlayerActive(video) && isPlayerPaused(video)) {
                    renderOverlay(fallbackNp || { enabled: true, actors: [], all_cast: [] });
                }
                return;
            }
            if (isPlayerActive(video) && isPlayerPaused(video)) {
                const liveSig = JSON.stringify({
                    a: data.actors || [],
                    m: data.music || null,
                    ac: (data.all_cast || []).length
                });
                if (!cachedSig || liveSig !== cachedSig) {
                    renderOverlay(data);
                }
            }
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (ctrl.signal.aborted || ctrl !== activeController) return;
            if (!lastData && isPlayerActive(video) && isPlayerPaused(video)) {
                renderOverlay(fallbackNp || { enabled: true, actors: [], all_cast: [] });
            }
        } finally {
            clearTimeout(analyzeTimeoutId);
            if (activeController === ctrl) activeController = null;
        }
    }

    function bindVideo(video) {
        if (!isPlayerVideo(video) || boundVideos.has(video)) return;
        boundVideos.add(video);
        ensureRootClick();

        video.addEventListener('pause', function () {
            if (video.ended) return;
            if (pauseTimer) clearTimeout(pauseTimer);
            pauseTimer = setTimeout(function () {
                analyzeCurrentPause(video);
            }, 300);
        });

        video.addEventListener('seeked', function () {
            if (!video.paused || video.ended) return;
            if (pauseTimer) clearTimeout(pauseTimer);
            pauseTimer = setTimeout(function () {
                analyzeCurrentPause(video);
            }, 300);
        });

        video.addEventListener('play', hideOverlay);
        video.addEventListener('ended', hideOverlay);
        video.addEventListener('seeking', hideOverlay);
        video.addEventListener('emptied', hideOverlay);
        video.addEventListener('loadstart', hideOverlay);
    }

    // Jellyfin Media Player (mpv) için <video> olmadan OSD durum takibi
    let lastMpvPaused = false;
    let lastMpvTicks = 0;
    let mpvDismissed = false;
    setInterval(function () {
        if (document.hidden) return;
        const hasV = !!currentVideo();
        const hasOsd = !hasV && hasNativeOsd();
        if (!hasV && !hasOsd) {
            if (document.documentElement.classList.contains('bray-on')) {
                hideOverlay();
            }
            mpvDismissed = false;
            lastMpvPaused = false;
            return;
        }
        syncMenuState();
        if (hasV) {
            lastMpvPaused = false;
            mpvDismissed = false;
            return;
        }
        ensureRootClick();
        const pausedNow = isOsdPaused();
        const parsedTicks = parseOsdPositionTicks();
        const ticksNow = parsedTicks != null ? parsedTicks : 0;
        if (!pausedNow) {
            mpvDismissed = false;
        }
        if (pausedNow && !lastMpvPaused && !mpvDismissed) {
            lastMpvPaused = true;
            lastMpvTicks = ticksNow;
            if (pauseTimer) clearTimeout(pauseTimer);
            pauseTimer = setTimeout(function () {
                analyzeCurrentPause(null);
            }, 250);
        } else if (!pausedNow && lastMpvPaused) {
            lastMpvPaused = false;
            hideOverlay();
        } else if (pausedNow && lastMpvPaused && !mpvDismissed && parsedTicks != null && Math.abs(ticksNow - lastMpvTicks) >= 10000000 && (ticksNow > 0 || lastMpvTicks >= 10000000)) {
            lastMpvTicks = ticksNow;
            if (activeController) {
                activeController.abort();
                activeController = null;
            }
            if (refreshController) {
                refreshController.abort();
                refreshController = null;
                isRefreshing = false;
            }
            if (pauseTimer) clearTimeout(pauseTimer);
            pauseTimer = setTimeout(function () {
                analyzeCurrentPause(null);
            }, 300);
        }
    }, 350);

    function scanVideos() {
        syncMenuState();
        const activeV = currentVideo();
        if (!activeV) {
            if (!hasNativeOsd()) {
                hideOverlay();
            }
            return;
        }
        bindVideo(activeV);
    }

    let lastHref = location.href;
    function checkNavigation() {
        if (location.href !== lastHref) {
            lastHref = location.href;
            hideOverlay();
        }
    }

    const origPushState = history.pushState;
    history.pushState = function () {
        const ret = origPushState.apply(this, arguments);
        checkNavigation();
        return ret;
    };
    const origReplaceState = history.replaceState;
    history.replaceState = function () {
        const ret = origReplaceState.apply(this, arguments);
        checkNavigation();
        return ret;
    };

    document.addEventListener('click', function (e) {
        if (e.target && e.target.closest && e.target.closest('.headerBackButton, .osdBackButton')) {
            mpvDismissed = true;
            hideOverlay();
            return;
        }
        setTimeout(syncMenuState, 30);
    }, true);

    window.addEventListener('hashchange', hideOverlay);
    window.addEventListener('popstate', hideOverlay);

    let mutTimer = null;
    const observer = new MutationObserver(function (mutations) {
        const rootEl = document.getElementById(ROOT_ID);
        if (mutations.every(function (m) {
            return m.target === document.documentElement || (rootEl && rootEl.contains(m.target));
        })) return;
        if (mutTimer) return;
        mutTimer = setTimeout(function () {
            mutTimer = null;
            checkNavigation();
            scanVideos();
        }, 120);
    });
    observer.observe(document.documentElement, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ['class', 'style', 'hidden', 'aria-hidden', 'open']
    });
    scanVideos();
})();
