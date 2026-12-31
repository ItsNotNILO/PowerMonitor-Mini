# PowerMonitor Mini

Aplicativo Android para monitorar **qualquer aparelho ligado numa tomada
inteligente** — geladeira, ventilador, ar-condicionado, aquecedor, o PC —
direto do celular, pela rede Wi-Fi de casa. **Sem PC ligado, sem internet
e sem nuvem**: o celular fala direto com a tomada.

É o companheiro de bolso do
[PowerMonitor](https://github.com/ItsNotNILO/PowerMonitor) de desktop
([site](https://itsnotnilo.github.io/PowerMonitor/)), que mede o consumo
do PC e guarda o histórico completo. O Mini nasceu para o caso contrário:
PC desligado (ou quebrado) e você querendo saber quanto o aparelho está
gastando — ou desligar o ventilador de madrugada sem levantar da cama e
sem abrir o aplicativo da tomada.

> **Estado atual:** versão **0.1.8**. A 0.1.7 foi a primeira estável,
> testada numa **Tapo P110 real** pelo autor (conectou, liga/desliga
> confirmado pela tomada, histórico completo e PDF real de conta de luz
> importado). A 0.1.8 troca o leitor de PDF pelo pacote oficial do projeto
> PdfPig, na versão com a correção da recursão sem limite com PDF montado
> (auditoria interna de 31/12/2026).

## O que ele faz

- **Agora**: potência ao vivo em W, consumo de hoje e do mês em kWh e
  **em reais**, projeção do mês, tensão/corrente e as **bandeirinhas
  tarifárias** no canto do cartão de potência (verde, amarela e vermelha
  ¹/² — só a vigente acesa, conforme a sua conta).
- **Liga/desliga** a tomada pelo celular. Desligar pede confirmação, para
  um toque acidental não derrubar nada.
- **Histórico**: gráfico por hora (últimas 24 h) e por dia, com navegação
  pelo mês atual e até 3 meses anteriores, puxado da memória da própria
  tomada ao abrir o app. Nada roda em segundo plano gastando bateria.
- **Conta de luz**: importa o **PDF da conta** e preenche distribuidora,
  tarifa, bandeira, ICMS e PIS/COFINS sozinho — é assim que o custo em
  R$ fica certo, com imposto e bandeira, não só o kWh cru. Também dá
  para digitar tudo na mão.
- **Várias tomadas** cadastradas, com troca rápida.
- **Tomada de demonstração**: dados simulados, sem rede e sem senha,
  sempre com o selo DEMONSTRAÇÃO na tela, para conhecer o app antes de
  cadastrar a tomada de verdade.
- Tema claro/escuro seguindo o celular. Textos em português.

## Como instalar

O app é distribuído como APK direto, fora da Play Store:

1. Baixe o APK da [versão 0.1.8](https://github.com/ItsNotNILO/PowerMonitor-Mini/releases/tag/v0.1.8).
2. Toque no arquivo e permita **"instalar aplicativos de fontes
   desconhecidas"** para o aplicativo que você usou para abrir
   (Arquivos/Chrome).
3. Abra o **PowerMonitor Mini**. Sem tomada cadastrada, ele mostra a
   tela vazia com o botão de cadastrar — ou adicione a tomada de
   demonstração para testar.

Requer celular **arm64** (praticamente qualquer Android atual).

## Como cadastrar a tomada

Hoje o Mini fala com **Tapo P110/P115** (as que medem energia):

1. Aba **Tomadas > Adicionar tomada**.
2. Nome (ex.: `Ventilador`), **IP da tomada** na rede de casa (no app
   Tapo: toque na tomada > engrenagem > Informações do dispositivo),
   e-mail e senha da sua **conta TP-Link**.
3. **Salvar e testar**: o app fala com a tomada na hora e, se não
   responder, explica o motivo provável.

A senha fica cifrada com chave do **Android Keystore** e o backup do
Android está desligado para este app. Sendo preciso: para entrar na
tomada, o app usa a senha (ou hashes/provas dela) **só na conversa com a
tomada, na rede de casa** — ela não vai para nuvem, analytics nem
servidor nenhum. Só **IP privado literal** de casa é aceito no cadastro
(nome, `.local`, loopback e porta diferente são recusados), conferido de
novo ao conectar. O protocolo antigo das Tapo (securePassthrough), em que
um aparelho falso na rede poderia receber a senha, **não é usado sozinho**:
só com permissão explícita por tomada, padrão desligado — P110/P115
atuais não precisam. Se a tomada recusar o login, o app para de tentar
sozinho (orçamento de tentativas anti-trava 2203, guardado no aparelho).

Dica: reserve o IP da tomada no roteador (DHCP fixo pelo MAC), senão o
IP pode mudar um dia e o app perde a tomada até você editar o cadastro.

## Limites (para não ter surpresa)

- **Mesmo Wi-Fi**: o celular precisa estar na rede de casa, a mesma da
  tomada. Da rua/4G não funciona — é o protocolo local da Tapo, sem
  nuvem no meio.
- **Internet não precisa**, mas o **roteador precisa estar de pé**: é
  ele que liga o celular à tomada.
- **Só Tapo P110/P115 por enquanto.** Shelly, Tasmota e Home Assistant
  existem no PowerMonitor de desktop; no Mini ficam para depois, se
  fizer falta.
- **O histórico mora na tomada** (7 dias hora a hora; dias do mês pelo
  total diário). O Mini não guarda banco próprio de consumo: resetou ou
  trocou a tomada, o histórico antigo vai junto. O arquivo de longo
  prazo continua sendo o PowerMonitor de desktop.
- Se a tomada só responder pelo protocolo antigo, o app avisa e não usa
  esse caminho sem a sua permissão explícita ao editar a tomada; com a
  permissão, mostra os watts ao vivo, mas liga/desliga e histórico ficam
  indisponíveis — a tela avisa em vez de fingir.
- Sem Play Store: atualização é baixar o APK novo e instalar por cima
  (mantém tomadas, senha e conta).

## Relação com o PowerMonitor de desktop

Os dois compartilham o núcleo: cálculo de custo, importador de conta em
PDF e cliente da tomada são o mesmo código. O de desktop mede/estima o
PC, guarda histórico permanente, calendário e ciclo da conta; o Mini é
leve e direto na tomada, para qualquer aparelho.

- Repositório do desktop: https://github.com/ItsNotNILO/PowerMonitor
- Site: https://itsnotnilo.github.io/PowerMonitor/

## Como compilar

Pré-requisitos: .NET 10 SDK com o workload `android`, JDK 17 e Android
SDK. Com os caminhos padrão do ambiente do mantenedor, basta:

```bash
./build.sh
```

O script roda os testes, compila em Release (sempre build limpo),
confere o APK gerado (um único ícone, classe presente, bibliotecas
nativas, impressão digital do certificado oficial) e deixa o resultado
em `dist/`. Caminhos podem ser ajustados por variáveis de ambiente
(`DOTNET`, `JAVA_HOME`, `ANDROID_SDK_ROOT`, `OUT_DIR`).

`TEST_BUILD=1 ./build.sh` gera a versão de teste, com um gravador de
teste (botão "Gravar teste" que gera um `.txt` compartilhável sem senha,
sem e-mail e com IP mascarado). Na compilação normal o gravador fica
fora do código compilado, e o gate do build prova a ausência dele.

Impressão digital do certificado oficial (SHA-256), para conferir que o
APK é o oficial: `9615ed4c43cbedc33df5c666b5fdb423b35dbf64acd01924afaff21ccb68d922`.

A **chave de assinatura oficial não faz parte deste repositório**. Sem
ela, o APK sai com assinatura de teste: instala e funciona, mas não
atualiza por cima do APK oficial. O mantenedor aponta `KEYSTORE` e
`KEYSTORE_PASS_FILE` para os arquivos guardados fora do repositório.

Testes (cálculo, importador, histórico, demonstração, bandeiras):

```bash
dotnet run --project tests/PowerMonitor.Mini.Tests
```

Estrutura: `src/PowerMonitor.Core` e `src/PowerMonitor.Tapo` são cópias
do núcleo do PowerMonitor de desktop (a cópia do Tapo ganhou leitura de
estado completo e liga/desliga); `src/PowerMonitor.Mini.Core` tem a
lógica pura do Mini; `src/PowerMonitor.Mini.Android` é o app
(.NET for Android, sem MAUI, interface nativa).

## Licença

[PolyForm Noncommercial 1.0.0](LICENSE), a mesma do PowerMonitor de
desktop: **grátis para uso pessoal**; uso comercial só com autorização
do autor.
