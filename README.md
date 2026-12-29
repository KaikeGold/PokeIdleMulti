# PokeIdle Multi

App leve para Windows que roda até 4 contas do [PokeIdle](https://pokeidle.io/app) ao mesmo tempo, num único processo do navegador (WebView2), cada conta com o próprio perfil isolado.

## Recursos

- De 1 a 4 contas (o máximo por usuário), com 5 modos de visualização: **Grade**, **Abas**, **Destaque** (Shift+clique numa conta pequena a torna a grande), **Colunas** e **Linhas**. Ctrl+1..4 maximiza uma conta, Ctrl+Tab passa para a próxima, Ctrl+0 volta à grade
- Interface compacta: os botões gerais ficam no canto do cabeçalho das contas, sem barra própria; as opções ficam em ⚙ Configurações (e no menu da bandeja)
- Recuperação automática: se a página de uma conta ou o navegador interno cair, ela é reaberta sozinha
- Aviso na bandeja quando uma conta volta para a tela de login
- Atualização do app pelas releases do GitHub, com um clique
- Tela adaptativa: o jogo preenche todo o espaço da conta, inclusive em ultrawide (21:9, 32:9), com pelo menos 1920x1080 de layout; dá para voltar ao 16:9 fixo em ⚙ Configurações
- Zoom por conta com Ctrl+scroll (50% a 300%), lembrado ao reabrir; ⚙ Configurações volta todas a 100%
- Botão **$**: abre o [precificador de Pokémon](https://briaoale.github.io/tools/precificador-pokemon/) numa janela pop-up por cima do app
- Imagem de fundo nas contas com a visualização desligada; na grade ela vira um mosaico. Para usar outra, coloque um `fundo.jpg` (ou `.png`) em `%LOCALAPPDATA%\PokeIdleMulti`, com o texto na linha `offtext=` do `config.ini`; ⚙ Configurações desliga
- Voltar/avançar, e cada conta reabre na mesma página e rolagem
- Som único para todas as contas: o app sempre abre mudo; 🔇 ou Ctrl+M liga e desliga
- Resolução interna reduzida (75/50/35%) para economizar GPU, mantendo o layout
- Contador e limite de FPS, menos animações, desligar a visualização de uma conta mantendo-a rodando
- Bandeja do sistema (fechar a janela ou INSERT): continua rodando em segundo plano, com opção de congelar as contas e de iniciar com o Windows
- Economia de CPU/RAM: contas ocultas (outra maximizada, outra aba ou app na bandeja) nunca são desenhadas, descarrega contas paradas no login, manda a memória ociosa para o disco ao ir para a bandeja e se passar de 600 MB lá
- Extensão [/hunt for PokeIdle](https://pokeidleguide.io/#hunt) já instalada, com atualização automática pela Chrome Web Store

## Usar

Baixe o `.zip` da última release, extraia numa pasta e abra `PokeIdleMulti.exe`.
Requer Windows 10/11 com o WebView2 Runtime (já vem no Windows 11).

Os dados (logins, configurações) ficam em `%LOCALAPPDATA%\PokeIdleMulti`.

## Compilar

```powershell
.\build.ps1
```

Usa o `csc.exe` do .NET Framework que já vem no Windows; na primeira vez baixa o SDK do WebView2 do NuGet. O resultado fica em `bin\`.

## Créditos

A extensão em `extensions/hunt` é a "/hunt for PokeIdle" (pokeidleguide.io), incluída sem modificações.
