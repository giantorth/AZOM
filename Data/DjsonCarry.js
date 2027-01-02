// Puts what a converted dashboard's formulas give into numbers a MOZA channel carries exactly
// (24 bits and a sign), and hands out the results by channel. SimHub loads it with the
// dashboard's own scripts; the decoders for the screen are in DashboardCarrier.cs.
var azom = (function () {
    var g = globalThis, items = {}, channels = {}, variables = {}, at = null, running = [], home = g.root;
    var baseRepeat = g.repeatindex, baseScreen = g.activescreenname, baseProp = g.$prop;
    var baseGet = g.getformulavalue, baseSet = g.setformulavalue;

    // A formula runs where it stood in the dashboard, with memory of its own.
    g.repeatindex = function (depth) {
        if (!at) return typeof baseRepeat === 'function' ? baseRepeat(depth || 0) : 1;
        var i = at.repeat.length - 1 - (depth || 0);
        return i >= 0 && i < at.repeat.length ? at.repeat[i] : 1;
    };
    g.activescreenname = function () { return at ? at.screen : typeof baseScreen === 'function' ? baseScreen() : ''; };
    g.getformulavalue = function (k, d) { return !at ? baseGet(k, d) : k in at.values ? at.values[k] : d; };
    g.setformulavalue = function (k, v) { return !at ? baseSet(k, v) : at.values[k] = v; };
    g.$prop = function (name) {
        var c = typeof name === 'string' ? name.charAt(0) : '';
        if (c === 'v' || c === 'V' || c === 'S' || c === 's') {
            var key = name.toLowerCase(), v = variables[key], own = at && key.indexOf('variable.') === 0 ? at.vars[key.slice(9)] : undefined;
            if (own !== undefined) return own && typeof own === 'object' ? variable(own) : own;
            if (v !== undefined) return v;
        }
        return baseProp(name);
    };

    // One that fails rests for a while, as in SimHub itself: an error takes far longer than a value.
    function run(item) {
        if (item.wait > Date.now()) return null;
        var outer = at, root = g.root, result = null;
        at = item; g.root = item.root;
        running.push(item);
        try { result = item.formula(); } catch (e) { item.wait = Date.now() + 5000; }
        running.pop();
        item.root = g.root; g.root = root; at = outer;
        return result;
    }

    // An error in one of SimHub's own functions ends the script, past any catch: the formula it
    // happened in is the last one still running, and is left out for 30 s, as SimHub does.
    function recover() {
        if (!running.length) return;
        running[running.length - 1].wait = Date.now() + 30000;
        running.forEach(function (f) { f.busy = false; });
        running = []; at = null; g.root = home;
    }

    // A dashboard variable with a formula, which may ask for itself.
    function variable(f) {
        if (f.busy) return null;
        f.busy = true;
        var v = run(f);
        f.busy = false;
        return v;
    }

    function prepare(f) {
        f.root = []; f.values = {}; f.repeat = f.repeat || []; f.screen = f.screen || ''; f.vars = f.vars || {};
        for (var k in f.vars) if (f.vars[k] && typeof f.vars[k] === 'object') prepare(f.vars[k]);
    }

    function isTrue(v) { return typeof v === 'string' ? /^\s*(true|[1-9])/i.test(v) : !!v; }

    function number(v, otherwise) {
        if (v !== null && typeof v === 'object') v = timespantoseconds(v);
        if (typeof v === 'boolean') return v ? 1 : 0;
        var n = typeof v === 'string' ? parseFloat(v) : v;
        return typeof n === 'number' && isFinite(n) ? n : otherwise || 0;
    }

    var names = { transparent: '#00000000', white: '#FFFFFF', black: '#000000', red: '#FF0000', green: '#008000', lime: '#00FF00', blue: '#0000FF',
        yellow: '#FFFF00', orange: '#FFA500', gray: '#808080', grey: '#808080', cyan: '#00FFFF', magenta: '#FF00FF', purple: '#800080' };

    // [a, r, g, b], or null.
    function color(v) {
        var s = String(v == null ? '' : v).trim();
        s = (names[s.toLowerCase()] || s).replace('#', '');
        if (/^[0-9a-f]{3,4}$/i.test(s)) s = s.replace(/./g, '$&$&');
        if (/^[0-9a-f]{6}$/i.test(s)) s = 'FF' + s;
        return /^[0-9a-f]{8}$/i.test(s) ? [0, 2, 4, 6].map(function (i) { return parseInt(s.substr(i, 2), 16); }) : null;
    }

    function encodeColor(v, otherwise) {
        var c = color(v) || color(otherwise) || [0, 0, 0, 0];
        if (c[0] === 0) return -1;
        if (c[0] === 255) return c[1] * 65536 + c[2] * 256 + c[3];
        return -2 - (Math.min(c[0] >> 2, 62) * 262144 + (c[1] >> 2) * 4096 + (c[2] >> 2) * 64 + (c[3] >> 2));
    }

    function choice(v, choices) {
        var i, best = 0, least = Infinity, c = color(v);
        for (i = 0; i < choices.length; i++) {
            if (choices[i] === v || String(choices[i]) === String(v)) return i;
            var o = color(choices[i]), far;
            if (c && o) {
                far = 0;
                for (var k = 0; k < 4; k++) far += Math.pow((k ? c[k] * c[0] - o[k] * o[0] : 255 * (c[0] - o[0])) / 255, 2);
            }
            else if (typeof choices[i] === 'number' && v != null) far = Math.abs(choices[i] - number(v));
            else continue;
            if (far < least) { least = far; best = i; }
        }
        return best;
    }

    // Number and time shapes, each with a range of its own; what is left goes as 4 characters.
    // n: number, t: m:ss, h: h:mm:ss; then decimals, sign, p for a leading 0.
    var shapes = 'n0:1e6,n1:1e6,n2:1e6,n3:1e6,n0+:2e5,n1+:2e5,n2+:2e5,n3+:2e5,n0-:2e5,n1-:2e5,n2-:2e5,n3-:2e5,n0p:10,n1p:100,n2p:1e3,n3p:1e4,'
        + 'n1+p:100,n2+p:1e3,n3+p:1e4,n1-p:100,n2-p:1e3,n3-p:1e4,t0:6e4,t1:36e3,t2:36e4,t3:36e5,t0p:600,t1p:6e3,t2p:6e4,t3p:6e5,'
        + 't0+:6e3,t1+:36e3,t2+:6e4,t3+:6e5,t0-:6e3,t1-:36e3,t2-:6e4,t3-:6e5,t3+p:6e5,t3-p:6e5,h0:36e4,h0p:36e3';
    var signs = ' 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ.:-+/%\u00B0#';
    var starts = {}, next = 1;
    shapes.split(',').forEach(function (s) { s = s.split(':'); starts[s[0]] = [next, +s[1]]; next += +s[1]; });

    function shaped(s) {
        var m = /^([+-]?)(?:(\d{1,3}):)?(?:(\d{1,3}):)?(\d{1,7})(?:[.,](\d{1,3}))?$/.exec(s);
        if (!m) return 0;
        var parts = [m[2], m[3], m[4]].filter(function (p) { return p !== undefined; }), first = parts[0], decimals = m[5] || '';
        for (var i = 1; i < parts.length; i++) if (parts[i].length !== 2 || +parts[i] > 59) return 0;
        if (first.length > 1 && first.charAt(0) === '0' && first.length !== 2) return 0;
        var whole = parts.reduce(function (sum, p) { return sum * 60 + +p; }, 0);
        var key = 'nth'.charAt(parts.length - 1) + decimals.length + m[1] + (first.length === 2 && first.charAt(0) === '0' ? 'p' : '');
        var value = whole * Math.pow(10, decimals.length) + +(decimals || 0), range = starts[key];
        return range && value < range[1] ? range[0] + value : 0;
    }

    function packed(s) {
        var upper = s.toUpperCase(), lower = s.toLowerCase(), how = s === upper ? 0 : s === lower ? 1 : 2, value = 0, n = 0;
        for (var i = 0; i < upper.length && n < 4; i++) {
            var c = signs.indexOf(upper.charAt(i));
            if (c < 0) continue;
            value += (c + 1) * Math.pow(46, n++);
        }
        return value ? -(how * 4477456 + value) : 0;
    }

    function encodeText(s) {
        s = String(s).trim();
        if (!s) return 0;
        var n = shaped(s);
        if (n) return n;
        if (s.length > 4) {
            // A number too long for 4 characters with its unit goes without the unit.
            var unit = /^([+-]?[\d:.,]*\d)\s*[^\d\s.,:][^\d]{0,3}$/.exec(s);
            if (unit && (n = shaped(unit[1]))) return n;
        }
        return packed(s);
    }

    function text(v, spec) {
        if (v == null) return '';
        if (spec && typeof v !== 'string') return format(v, spec, false);
        return typeof v === 'object' ? format(v, '', false) : String(v);
    }

    function value(id) {
        var o = items[id], i;
        switch (o.kind) {
            case 'flag': for (i = 0; i < o.all.length; i++) if (!isTrue(run(o.all[i]))) return 0; return 1;
            case 'choice': return choice(run(o.all[0]), o.choices);
            case 'size': return Math.max(1, Math.min(2047, Math.round(number(run(o.all[0]), o.otherwise)) + 512));
            case 'color': return encodeColor(run(o.all[0]), o.otherwise);
            case 'text': return encodeText(text(run(o.all[0]), o.format));
            case 'string': return text(run(o.all[0]), o.format);
            default: return number(run(o.all[0]), o.otherwise);
        }
    }

    // A value as its part of a shared string.
    function part(id) {
        var o = items[id], v = run(o.all[0]);
        if (o.kind === 'color') {
            var c = color(v) || color(o.otherwise);
            return !c || c[0] === 0 ? '' : c.slice(c[0] === 255 ? 1 : 0).map(function (n) { return ('0' + n.toString(16)).slice(-2); }).join('');
        }
        if (o.kind === 'number' || o.kind === 'source' && typeof v !== 'string') return String(+number(v, o.otherwise).toPrecision(7));
        return text(v, o.format).replace(/\|/g, '/');
    }

    function bytes(s) { return s.replace(/[\u0080-\u07ff]/g, '..').replace(/[\u0800-\uffff]/g, '...').length; }

    // A string channel takes 100 characters and 127 bytes: names give way before numbers do.
    function share(ids) {
        var parts = ids.map(part), all;
        while ((all = parts.join('|')).length > 100 || bytes(all) > 120) {
            var at = -1;
            for (var i = 0; i < parts.length; i++)
                if (/[^\d.:+-]/.test(parts[i]) && items[ids[i]].kind !== 'color' && (at < 0 || parts[i].length > parts[at].length)) at = i;
            if (at < 0 || parts[at].length < 3) { parts.pop(); continue; }
            parts[at] = parts[at].slice(0, -1);
        }
        return all;
    }

    return {
        item: function (id, o) {
            o.all.forEach(prepare);
            items[id] = o;
        },
        variable: function (name, v) {
            variables[name] = v;
        },
        // What a channel carries: [[id, bits], ...], the first one lowest.
        carry: function (channel, ids) { channels[channel] = ids; },
        // The values of a string channel, in order.
        share: function (channel, ids) { channels[channel] = { shared: ids }; },
        channel: function (channel) {
            recover();
            var ids = channels[channel];
            if (ids.shared) return share(ids.shared);
            if (ids.length === 1) return value(ids[0][0]);
            var sum = 0, place = 1;
            for (var i = 0; i < ids.length; i++) { sum += value(ids[i][0]) * place; place *= Math.pow(2, ids[i][1]); }
            return sum;
        },
        value: value, encodeText: encodeText, encodeColor: encodeColor, shapes: shapes, signs: signs
    };
})();
