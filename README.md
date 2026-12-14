# PokeIdle Multi

App leve para Windows que roda até 4 contas do [PokeIdle](https://pokeidle.io/app) ao mesmo tempo, num único processo do navegador (WebView2), cada conta com o próprio perfil isolado.

## Recursos

- De 1 a 4 contas (o máximo por usuário), em grade ou com uma em foco (Ctrl+1..4, Ctrl+0 volta à grade)
- Aba **Lives**, separada por conta do jogo: cada conta tem a **sua própria Twitch e a sua própria Kick** (login próprio, o app avisa e bloqueia se a mesma conta da Twitch/Kick estiver em duas contas do jogo) e até **5 lives** (no máximo 3 na mesma plataforma). As lives abrem a página real do canal, com chat e pontos do canal, na qualidade mais baixa e sem som (o som é escolhido no app). Depois de ligadas, continuam rodando em qualquer aba e na bandeja. O ▾ de cada live lista os **streamers oficiais do jogo ao vivo** (com pontos ativos primeiro, por espectadores), e o **⚡ Auto** mantém as lives da conta nesses canais, trocando quando uma live acaba. Links de canal da Twitch/Kick clicados no jogo abrem nas lives da conta. O app também avisa se a Twitch/Kick logada não é a mesma vinculada àquela conta no jogo
- Barra compacta; as opções ficam em ⚙ Configurações (e no menu da bandeja)
- Recuperação automática: se a página de uma conta ou o navegador interno cair, ela é reaberta sozinha
- Aviso na bandeja quando uma conta volta para a tela de login
- Atualização do app pelas releases do GitHub, com um clique
- Cada conta renderiza como 1920x1080 a 100%, em qualquer tamanho de tela
- Voltar/avançar, e cada conta reabre na mesma página e rolagem
- Volume individual, mudo por conta e "Mutar/Desmutar todas" (Ctrl+M)
- Resolução interna reduzida (75/50/35%) para economizar GPU, mantendo o layout em 1920x1080
- Contador e limite de FPS, menos animações, desligar a visualização de uma conta mantendo-a rodando
- Bandeja do sistema: continua rodando em segundo plano, com opção de congelar as contas e de iniciar com o Windows
- Economia de CPU/RAM: pausa o desenho das contas ocultas, descarrega contas paradas no login, manda memória ociosa para o disco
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
