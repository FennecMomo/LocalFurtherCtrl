// Executed only in an empty, local WebView. Native code owns signalling,
// file I/O and verification. Never evaluate the answer as script.
(async () => {
    const bridge = window.chrome.webview;
    const post = text => bridge.postMessage(text);
    let pc, channel, stopped = false;
    const fail = () => {
        if (stopped) return;
        stopped = true;
        post("error");
        if (pc) pc.close();
    };
    try {
        pc = new RTCPeerConnection({ iceServers: [{ urls: "stun:stun.cloudflare.com:3478" }] });
        channel = pc.createDataChannel("share", { ordered: true });
        channel.binaryType = "arraybuffer";
        channel.onclose = channel.onerror = fail;
        channel.onmessage = ({ data }) => {
            if (stopped) return;
            if (data === "end") { post("end"); return; }
            if (!(data instanceof ArrayBuffer) || !data.byteLength || data.byteLength > 262144)
                return fail();
            const bytes = new Uint8Array(data);
            let raw = "";
            for (let i = 0; i < bytes.length; i += 8192)
                raw += String.fromCharCode(...bytes.subarray(i, i + 8192));
            post("B" + btoa(raw));
        };
        const receive = async message => {
            if (stopped) return;
            try {
                if (message === "verified") {
                    channel.send("verified");
                    post("ack");
                } else {
                    await pc.setRemoteDescription({ type: "answer", sdp: message });
                }
            } catch (_) { fail(); }
        };
        bridge.addEventListener("message", e => receive(e.data));
        await pc.setLocalDescription(await pc.createOffer());
        for (let i = 0; i < 40 && pc.iceGatheringState !== "complete"; ++i)
            await new Promise(resolve => setTimeout(resolve, 25));
        if (!stopped) post("O" + pc.localDescription.sdp);
    } catch (_) { fail(); }
})();
