(function () {
    "use strict";
    console.log("[YouTube Self-Hosted YouTubeHub Hub] Client script active");

    function getUserId() {
        return (window.ApiClient && window.ApiClient.getCurrentUserId && window.ApiClient.getCurrentUserId()) || "default";
    }

    function token() {
        return (window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken()) || "";
    }

    // The plugin API requires the Jellyfin session token; plain fetch() sends none.
    function apiFetch(url, options) {
        options = options || {};
        options.headers = Object.assign({}, options.headers, { "X-Emby-Token": token() });
        return fetch(url, options);
    }

    function esc(s) {
        return (s || "").replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
    }

    function injectTopSearchButton() {
        var headerRight = document.querySelector(".headerRight");
        if (!headerRight || document.getElementById("ytYouTubeHubBtn")) return;

        var btn = document.createElement("button");
        btn.id = "ytYouTubeHubBtn";
        btn.type = "button";
        btn.className = "paper-icon-button-light";
        btn.title = "YouTube & YouTube Music — Self-Hosted Hub";
        btn.style.cssText = "color:#ff3b30;font-weight:bold;font-size:13px;padding:4px 10px;border:1px solid #ff3b30;border-radius:6px;margin-right:8px;cursor:pointer;background:rgba(229,9,20,0.12);";
        btn.textContent = "▶ YouTube";
        btn.onclick = function () { openYouTubeHub("home"); };
        headerRight.insertBefore(btn, headerRight.firstChild);
    }

    function openYouTubeHub(initialTab) {
        var existing = document.getElementById("ytYouTubeHubModal");
        if (existing) existing.remove();

        var pollTimer = null;
        var uid = getUserId();
        var modal = document.createElement("div");
        modal.id = "ytYouTubeHubModal";
        modal.style.cssText = "position:fixed;inset:0;background:rgba(10,10,12,0.96);z-index:99999;display:flex;flex-direction:column;padding:20px;overflow-y:auto;color:#fff;font-family:sans-serif;";
        modal.innerHTML =
            '<div style="max-width:1160px;width:100%;margin:0 auto;">' +
            '<div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:14px;flex-wrap:wrap;gap:10px;">' +
            '<div style="display:flex;align-items:center;gap:10px;"><h2 style="margin:0;color:#ff3b30;">▶ YouTube</h2><span id="ytStoreBadge" style="font-size:12px;color:#aaa;background:#1c1c1e;padding:4px 8px;border-radius:4px;">Self-Hosted</span></div>' +
            '<div style="display:flex;gap:8px;align-items:center;">' +
            '<button id="ytBtnLinkAccount" style="background:#27272a;color:#fff;border:1px solid #444;padding:7px 12px;border-radius:6px;cursor:pointer;font-size:13px;">🔑 Account / Import</button>' +
            '<button id="ytModalClose" style="background:#333;color:#fff;border:none;padding:7px 14px;border-radius:6px;cursor:pointer;">✕</button>' +
            '</div></div>' +

            '<div id="ytAccountPanel" style="display:none;background:#18181b;border:1px solid #e50914;border-radius:8px;padding:14px;margin-bottom:14px;">' +
            '<div id="ytAccountInfo" style="font-size:13px;margin-bottom:10px;">Lade Status...</div>' +
            '<div style="display:flex;gap:8px;flex-wrap:wrap;">' +
            '<button id="ytStartDeviceAuth" style="background:#e50914;color:#fff;border:none;padding:8px 14px;border-radius:6px;font-weight:bold;cursor:pointer;font-size:13px;">🔑 Google Account verknüpfen</button>' +
            '<button id="ytImportGoogleBtn" style="background:#27272a;color:#fff;border:1px solid #555;padding:8px 14px;border-radius:6px;cursor:pointer;font-size:13px;">⬇️ Google Abos/Playlists importieren</button>' +
            '</div>' +
            '<div id="ytDeviceCodeArea" style="display:none;margin-top:10px;padding:10px;background:#111;border-radius:6px;">' +
            '<div style="font-size:12px;color:#ccc;">Öffne <a href="https://www.google.com/device" target="_blank" style="color:#ff4d4d;font-weight:bold;">google.com/device</a> und gib den Code ein:</div>' +
            '<div id="ytUserCodeDisplay" style="font-size:20px;font-weight:bold;letter-spacing:3px;margin:6px 0;">---</div>' +
            '<div id="ytDevicePollStatus" style="font-size:12px;color:#aaa;">Warte auf Bestätigung...</div>' +
            '</div></div>' +

            '<div style="display:flex;gap:8px;margin-bottom:12px;flex-wrap:wrap;">' +
            '<input id="ytSearchInput" type="text" placeholder="Suche Videos, Kanäle, Playlists oder füge YouTube-Link ein..." style="flex:1;min-width:240px;padding:10px 14px;border-radius:8px;border:1px solid #333;background:#18181b;color:#fff;font-size:14px;" />' +
            '<button id="ytSearchGo" style="background:#e50914;color:#fff;border:none;padding:10px 18px;border-radius:8px;font-weight:bold;cursor:pointer;">Suchen / Öffnen</button>' +
            '</div>' +

            '<div id="ytNavTabs" style="display:flex;gap:8px;margin-bottom:16px;flex-wrap:wrap;">' +
            '<button data-tab="home" class="yt-tab" style="background:#e50914;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">🏠 Home</button>' +
            '<button data-tab="subscriptions" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">📺 Abos</button>' +
            '<button data-tab="watch-later" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">⏱️ Später</button>' +
            '<button data-tab="liked" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">👍 Liked</button>' +
            '<button data-tab="playlists" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">📁 Playlists</button>' +
            '<button data-tab="history" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">🕒 Verlauf</button>' +
            '<button data-tab="trending" class="yt-tab" style="background:#27272a;color:#fff;border:none;padding:7px 13px;border-radius:20px;cursor:pointer;font-size:13px;">🔥 Trends</button>' +
            '</div>' +

            '<div id="ytAudioPlayerBar" style="display:none;background:#18181b;border:1px solid #333;border-radius:8px;padding:10px;margin-bottom:14px;align-items:center;gap:12px;">' +
            '<div id="ytAudioNowPlaying" style="font-weight:bold;font-size:13px;flex:1;">🎵 Audio</div>' +
            '<audio id="ytAudioElement" controls autoplay style="height:34px;width:300px;"></audio>' +
            '</div>' +
            '<div id="ytSearchResults" style="display:grid;grid-template-columns:repeat(auto-fill,minmax(250px,1fr));gap:14px;"></div>' +
            '</div>';

        document.body.appendChild(modal);
        document.getElementById("ytModalClose").onclick = function () {
            if (pollTimer) clearInterval(pollTimer);
            modal.remove();
        };

        apiFetch("/api/youtubePlugin/selfhosted/status?userId=" + encodeURIComponent(uid))
            .then(function (r) { return r.json(); })
            .then(function (s) {
                var b = document.getElementById("ytStoreBadge");
                if (b) b.textContent = "Self-Hosted (" + s.backend + " • " + s.subscriptions + " Abos • " + s.likes + " Likes)";
            }).catch(function () {});

        document.getElementById("ytBtnLinkAccount").onclick = async function () {
            var panel = document.getElementById("ytAccountPanel");
            panel.style.display = panel.style.display === "none" ? "block" : "none";
            try {
                var r = await apiFetch("/api/youtubePlugin/users");
                var d = await r.json();
                var me = (d.users || []).find(function (u) {
                    return (u.id && u.id.replace(/-/g, "") === uid.replace(/-/g, "")) || u.username.toLowerCase() === uid.toLowerCase();
                });
                var infoEl = document.getElementById("ytAccountInfo");
                infoEl.innerHTML = me && me.isLinked
                    ? '👤 <strong>' + esc(me.username) + '</strong> — <span style="color:#4cd964;">✅ Google verknüpft (' + esc(me.linkedAccount) + ')</span>'
                    : '👤 <strong>' + esc(me ? me.username : uid) + '</strong> — <span style="color:#aaa;">Self-Hosted Modus aktiv (kein Google-Login nötig)</span>';
            } catch (e) {}
        };

        document.getElementById("ytImportGoogleBtn").onclick = async function () {
            var btn = document.getElementById("ytImportGoogleBtn");
            btn.textContent = "Importiere...";
            try {
                var r = await apiFetch("/api/youtubePlugin/google/import?userId=" + encodeURIComponent(uid), { method: "POST" });
                var d = await r.json();
                btn.textContent = "✅ " + d.subscriptions + " Abos, " + d.playlists + " Playlists, " + d.likes + " Likes";
            } catch (e) {
                btn.textContent = "❌ Import fehlgeschlagen";
            }
        };

        document.getElementById("ytStartDeviceAuth").onclick = async function () {
            if (pollTimer) clearInterval(pollTimer);
            var r = await apiFetch("/api/youtubePlugin/auth/device-code", { method: "POST" });
            var data = await r.json();
            document.getElementById("ytDeviceCodeArea").style.display = "block";
            document.getElementById("ytUserCodeDisplay").textContent = data.user_code || "ERROR";
            if (data.device_code) {
                pollTimer = setInterval(async function () {
                    try {
                        var pr = await apiFetch("/api/youtubePlugin/auth/poll?deviceCode=" + encodeURIComponent(data.device_code) + "&jellyfinUserId=" + encodeURIComponent(uid), { method: "POST" });
                        var pd = await pr.json();
                        if (pd.success) {
                            clearInterval(pollTimer);
                            document.getElementById("ytDevicePollStatus").style.color = "#4cd964";
                            document.getElementById("ytDevicePollStatus").textContent = "✅ Verknüpft mit " + pd.accountName;
                        }
                    } catch (e) {}
                }, (data.interval || 5) * 1000);
            }
        };

        function renderVideos(items) {
            var c = document.getElementById("ytSearchResults");
            if (!items || items.length === 0) {
                c.innerHTML = '<div style="color:#888;">Keine Einträge gefunden.</div>';
                return;
            }
            c.innerHTML = items.map(function (v) {
                var thumb = v.ThumbnailUrl || ("https://i.ytimg.com/vi/" + v.VideoId + "/hqdefault.jpg");
                return '<div style="background:#18181b;border-radius:8px;overflow:hidden;border:1px solid #2c2c2e;display:flex;flex-direction:column;">' +
                    '<img src="' + esc(thumb) + '" style="width:100%;aspect-ratio:16/9;object-fit:cover;" />' +
                    '<div style="padding:10px;flex:1;display:flex;flex-direction:column;justify-content:space-between;">' +
                    '<div><div style="font-weight:bold;font-size:13px;margin-bottom:4px;">' + esc(v.Title) + '</div>' +
                    '<div style="font-size:12px;color:#aaa;">' + esc(v.ChannelTitle || "") + '</div></div>' +
                    '<div style="margin-top:8px;display:flex;gap:5px;flex-wrap:wrap;">' +
                    '<a href="#" data-open="' + esc(v.VideoId) + '" style="background:#e50914;color:#fff;text-decoration:none;padding:5px 9px;border-radius:4px;font-size:12px;font-weight:bold;">▶ Play</a>' +
                    '<button data-audio="' + esc(v.VideoId) + '" data-title="' + esc(v.Title) + '" style="background:#7e22ce;color:#fff;border:none;padding:5px 8px;border-radius:4px;font-size:12px;cursor:pointer;">🎵</button>' +
                    '<button data-like="' + esc(v.VideoId) + '" data-title="' + esc(v.Title) + '" data-chan="' + esc(v.ChannelTitle || "") + '" style="background:#27272a;color:#fff;border:none;padding:5px 8px;border-radius:4px;font-size:12px;cursor:pointer;">👍</button>' +
                    '<button data-wl="' + esc(v.VideoId) + '" data-title="' + esc(v.Title) + '" data-chan="' + esc(v.ChannelTitle || "") + '" style="background:#27272a;color:#fff;border:none;padding:5px 8px;border-radius:4px;font-size:12px;cursor:pointer;">⏱️</button>' +
                    (v.ChannelId ? '<button data-sub="' + esc(v.ChannelId) + '" data-chantitle="' + esc(v.ChannelTitle || "") + '" style="background:#27272a;color:#fff;border:none;padding:5px 8px;border-radius:4px;font-size:12px;cursor:pointer;">🔔 Abo</button>' : '') +
                    '</div></div></div>';
            }).join("");
            wireCardActions(c);
        }

        function wireCardActions(c) {
            c.querySelectorAll("a[data-open]").forEach(function (a) {
                a.onclick = async function (e) {
                    e.preventDefault();
                    var r = await apiFetch("/api/youtubePlugin/open?url=" + encodeURIComponent("https://youtube.com/watch?v=" + a.getAttribute("data-open")));
                    var d = await r.json();
                    if (d.virtualId) window.location.href = "/web/index.html#!/details?id=" + d.virtualId;
                };
            });
            c.querySelectorAll("button[data-audio]").forEach(function (b) {
                b.onclick = function () {
                    document.getElementById("ytAudioPlayerBar").style.display = "flex";
                    document.getElementById("ytAudioNowPlaying").textContent = "🎵 " + b.getAttribute("data-title");
                    var el = document.getElementById("ytAudioElement");
                    el.src = "/api/youtubePlugin/stream/" + encodeURIComponent(b.getAttribute("data-audio")) + "/audio.m4a?api_key=" + encodeURIComponent(token());
                    el.play();
                };
            });
            c.querySelectorAll("button[data-like]").forEach(function (b) {
                b.onclick = async function () {
                    await apiFetch("/api/youtubePlugin/likes/" + encodeURIComponent(b.getAttribute("data-like")) + "?liked=true&title=" + encodeURIComponent(b.getAttribute("data-title")) + "&channelTitle=" + encodeURIComponent(b.getAttribute("data-chan")) + "&userId=" + encodeURIComponent(uid), { method: "POST" });
                    b.textContent = "❤️";
                };
            });
            c.querySelectorAll("button[data-wl]").forEach(function (b) {
                b.onclick = async function () {
                    await apiFetch("/api/youtubePlugin/playlists/WL/items/" + encodeURIComponent(b.getAttribute("data-wl")) + "?title=" + encodeURIComponent(b.getAttribute("data-title")) + "&channelTitle=" + encodeURIComponent(b.getAttribute("data-chan")) + "&userId=" + encodeURIComponent(uid), { method: "POST" });
                    b.textContent = "✅";
                };
            });
            c.querySelectorAll("button[data-sub]").forEach(function (b) {
                b.onclick = async function () {
                    await apiFetch("/api/youtubePlugin/subscriptions/" + encodeURIComponent(b.getAttribute("data-sub")) + "?title=" + encodeURIComponent(b.getAttribute("data-chantitle")) + "&userId=" + encodeURIComponent(uid), { method: "POST" });
                    b.textContent = "🔔 Abonniert";
                };
            });
        }

        async function loadTab(tab) {
            document.querySelectorAll(".yt-tab").forEach(function (t) {
                t.style.background = t.getAttribute("data-tab") === tab ? "#e50914" : "#27272a";
            });
            var c = document.getElementById("ytSearchResults");
            c.innerHTML = '<div style="color:#aaa;">Lade ' + esc(tab) + '...</div>';

            if (tab === "playlists") {
                var pr = await apiFetch("/api/youtubePlugin/playlists?userId=" + encodeURIComponent(uid));
                var pd = await pr.json();
                var pls = pd.playlists || [];
                c.innerHTML = pls.length === 0 ? '<div style="color:#888;">Keine Playlists vorhanden.</div>' : pls.map(function (p) {
                    return '<div style="background:#18181b;border:1px solid #333;border-radius:8px;padding:14px;"><strong>📁 ' + esc(p.title) + '</strong><div style="font-size:12px;color:#aaa;margin-top:4px;">' + p.itemCount + ' Videos</div></div>';
                }).join("");
                return;
            }

            var r = await apiFetch("/api/youtubePlugin/feed/" + encodeURIComponent(tab) + "?userId=" + encodeURIComponent(uid));
            var d = await r.json();
            renderVideos(d.items || []);
        }

        async function runSearchOrOpen() {
            var q = document.getElementById("ytSearchInput").value.trim();
            if (!q) return;
            var c = document.getElementById("ytSearchResults");
            if (q.indexOf("http") === 0 || q.indexOf("youtu.be") !== -1 || q.indexOf("youtube.com") !== -1 || q.indexOf("@") === 0) {
                c.innerHTML = '<div style="color:#aaa;">Öffne YouTube-Link...</div>';
                var or = await apiFetch("/api/youtubePlugin/open?url=" + encodeURIComponent(q));
                var od = await or.json();
                if (od.kind === "video" && od.item) { renderVideos([od.item]); return; }
                if (od.videos) { renderVideos(od.videos); return; }
            }
            c.innerHTML = '<div style="color:#aaa;">Suche auf YouTube...</div>';
            var r = await apiFetch("/api/youtubePlugin/search/all?q=" + encodeURIComponent(q));
            var d = await r.json();
            renderVideos(d.videos || []);
        }

        document.querySelectorAll(".yt-tab").forEach(function (t) {
            t.onclick = function () { loadTab(t.getAttribute("data-tab")); };
        });
        document.getElementById("ytSearchGo").onclick = runSearchOrOpen;
        document.getElementById("ytSearchInput").onkeydown = function (e) { if (e.key === "Enter") runSearchOrOpen(); };

        loadTab(initialTab || "home");
    }

    setInterval(injectTopSearchButton, 2500);
})();
