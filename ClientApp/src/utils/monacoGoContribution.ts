import * as monaco from 'monaco-editor/editor/editor.api.js';
import { conf, language } from 'monaco-editor/languages/definitions/go/go.js';

monaco.languages.register({
	id: 'go',
	aliases: ['Go', 'go'],
	extensions: ['.go'],
	mimetypes: ['text/x-go'],
});
monaco.languages.setLanguageConfiguration('go', conf);
monaco.languages.setMonarchTokensProvider('go', language);
