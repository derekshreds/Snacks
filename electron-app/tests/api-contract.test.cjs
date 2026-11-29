const assert = require('node:assert/strict');
const { readFile, readdir } = require('node:fs/promises');
const path = require('node:path');
const test = require('node:test');

const repoRoot = path.resolve(__dirname, '..', '..');
const sourceRoot = path.join(repoRoot, 'Snacks');
const mediaServerRoot = path.join(sourceRoot, 'MediaServer');
const docsPath = path.join(repoRoot, 'Snacks', 'wwwroot', 'docs', 'index.html');

// Never scanned: build output, client assets, and the uncompiled prototype holding folder.
const SKIPPED_DIRECTORIES = new Set(['bin', 'obj', 'node_modules', 'wwwroot']);

// One C# attribute, allowing one level of nested brackets (e.g. `typeof(Foo[])`).
const ATTRIBUTE = String.raw`\[(?:[^\[\]]|\[[^\[\]]*\])*\]`;
// Action return types that make a method an HTTP endpoint (wrapped in Task<>/ValueTask<> or not).
const RESULT_TYPE = /\b(?:IActionResult|ActionResult|IResult|Results)\b/;

function normalizePath(value) {
    const pathOnly = value.split('?')[0];
    return ('/' + pathOnly).replace(/\/+/g, '/').replace(/\/$/, '') || '/';
}

/** Every `*Controller.cs` under `dir`, recursively. */
async function controllerFiles(dir) {
    const files = [];
    for (const entry of await readdir(dir, { withFileTypes: true })) {
        if (entry.isDirectory()) {
            if (!SKIPPED_DIRECTORIES.has(entry.name)) files.push(...await controllerFiles(path.join(dir, entry.name)));
        } else if (entry.name.endsWith('Controller.cs')) {
            files.push(path.join(dir, entry.name));
        }
    }
    return files;
}

// Removes C# comments (line, XML-doc and block comments) while leaving string and char literals
// intact, so a comment between attributes never hides one (a missed [Route] would silently drop a
// controller's routes) and a slash-star inside a string or a doc comment never opens a fake block
// comment.
function stripComments(source) {
    let out = '';
    for (let i = 0; i < source.length; i++) {
        const c = source[i];
        const next = source[i + 1];
        if (c === '/' && next === '/') {                       // line comment (incl. XML doc)
            while (i < source.length && source[i] !== '\n') i++;
            out += '\n';
        } else if (c === '/' && next === '*') {                // block comment
            const end = source.indexOf('*/', i + 2);
            i = end < 0 ? source.length : end + 1;
            out += ' ';
        } else if (c === '"' || c === "'") {                   // string / char literal
            const verbatim = c === '"' && source[i - 1] === '@';
            let j = i + 1;
            while (j < source.length) {
                if (!verbatim && source[j] === '\\') { j += 2; continue; }
                if (source[j] === c) {
                    if (verbatim && source[j + 1] === '"') { j += 2; continue; }
                    break;
                }
                j++;
            }
            out += source.slice(i, j + 1);
            i = j;
        } else {
            out += c;
        }
    }
    return out;
}

/** Public `METHOD /path` routes declared by the controllers in one C# source file. */
function publicRoutes(rawSource) {
    const source = stripComments(rawSource);
    const routes = [];
    const controllerPattern = new RegExp(
        String.raw`((?:${ATTRIBUTE}\s*)*)public\s+(?:(?:sealed|abstract|partial)\s+)*class\s+\w+Controller\b`, 'g');
    const actionPattern = new RegExp(
        String.raw`((?:${ATTRIBUTE}\s*)+)public\s+(?:static\s+)?(?:async\s+)?([\w<>\[\]?,.\s]+?)\s+(\w+)\s*\(`, 'g');

    const controllers = [...source.matchAll(controllerPattern)];
    for (let index = 0; index < controllers.length; index++) {
        const controller = controllers[index];
        const controllerRoute = controller[1].match(/\[Route\(\s*"([^"]+)"/)?.[1] ?? '';
        const body = source.slice(controller.index + controller[0].length, controllers[index + 1]?.index ?? source.length);

        for (const action of body.matchAll(actionPattern)) {
            if (!RESULT_TYPE.test(action[2])) continue;
            // One action can advertise several verbs (e.g. GET + HEAD); each needs its own documentation row.
            for (const verb of action[1].matchAll(/\[Http(Get|Post|Put|Delete|Patch|Head)(?:\(\s*"([^"]*)")?/g)) {
                const method = verb[1].toUpperCase();
                const template = verb[2] ?? '';
                const combined = template.startsWith('/') ? template : [controllerRoute, template].filter(Boolean).join('/');
                const route = normalizePath(combined);
                if ((route.startsWith('/api/') || route === '/metrics') && !route.startsWith('/api/cluster/'))
                    routes.push(`${method} ${route}`);
            }
        }
    }
    return routes;
}

/** `METHOD /path` pairs documented as rows (method badge + path code in the same `<tr>`). */
function documentedRoutes(html) {
    const documented = new Set();
    for (const row of html.matchAll(/<tr\b[^>]*>([\s\S]*?)<\/tr>/g)) {
        const routePath = row[1].match(/<code>(\/[^<]+)<\/code>/)?.[1];
        if (!routePath) continue;
        for (const method of row[1].matchAll(/<span\s+class="method\b[^"]*">\s*(GET|POST|PUT|DELETE|PATCH|HEAD)\s*<\/span>/g))
            documented.add(`${method[1]} ${normalizePath(routePath)}`);
    }
    return documented;
}

test('route discovery covers nested controllers, stacked verbs, and every result type', () => {
    const source = `
        /// <summary> Lives next to <c>/api/queue/*</c>, which must not open a block comment. </summary>
        [ApiController]
        [Route("api/first")]
        public sealed class FirstController : ControllerBase {
            [HttpPatch("{id}")]
            [ProducesResponseType(typeof(Item[]), 200)]
            public IActionResult Update(int id) => Ok();

            [HttpGet("typed")]
            public async Task<ActionResult<List<Item>>> Typed() => new List<Item>();

            [HttpGet("helper")]
            public string NotAnEndpoint() => "";
        }
        [Route("api/second")]
        [ApiExplorerSettings(IgnoreApi = false)] // a trailing comment must not hide [Route]
        /* nor a block comment */
        public sealed class SecondController : ControllerBase {
            [HttpGet("audio")]
            // HEAD shares the action.
            [HttpHead("audio")]
            public async Task<IActionResult> Audio() => Ok();

            [HttpPost("minimal")]
            public IResult Minimal() => Results.Ok();

            [HttpDelete("union/{id}")]
            public async ValueTask<Results<Ok<Item>, NotFound>> Union(int id) => TypedResults.NotFound();

            [HttpPut("/api/absolute")]
            public ActionResult Absolute() => Content("http://example/*");

            [Route("api/second/{**path}", Order = int.MaxValue)]
            public IActionResult CatchAll() => NotFound();
        }`;
    assert.deepEqual(publicRoutes(source), [
        'PATCH /api/first/{id}',
        'GET /api/first/typed',
        'GET /api/second/audio',
        'HEAD /api/second/audio',
        'POST /api/second/minimal',
        'DELETE /api/second/union/{id}',
        'PUT /api/absolute',
    ]);
});

test('every public controller route appears in the HTML API reference', async () => {
    const routes = [];
    const mediaServerRoutes = [];
    for (const file of await controllerFiles(sourceRoot)) {
        const found = publicRoutes(await readFile(file, 'utf8'));
        routes.push(...found);
        if (file.startsWith(mediaServerRoot + path.sep)) mediaServerRoutes.push(...found);
    }

    const docs = await readFile(docsPath, 'utf8');
    const missing = [...new Set(routes)].filter(route => !documentedRoutes(docs).has(route));
    assert.deepEqual(missing, [], `Routes missing from docs:\n${missing.join('\n')}`);
    assert.ok(routes.length >= 70, `Expected a broad public API, found only ${routes.length} routes`);

    // Optional media server routes are documented in their own section, added by the phase that adds them.
    assert.ok(mediaServerRoutes.length > 0, 'Expected media server controllers under Snacks/MediaServer');
    const section = docs.match(/<section id="api-media-server">([\s\S]*?)<\/section>/)?.[1];
    assert.ok(section, 'Missing the "Optional: Media Server" API section (#api-media-server)');
    const outside = mediaServerRoutes.filter(route => !documentedRoutes(section).has(route));
    assert.deepEqual(outside, [], `Media server routes not documented under #api-media-server:\n${outside.join('\n')}`);
});
