// The Finly page in Jellyfin's dashboard. It reads and saves through the plugin's admin routes, /Finly/Admin,
// which answer only an admin.

function countText(count) {
    return count === 1 ? '1 subscription' : count + ' subscriptions';
}

function statusText(state) {
    return state.sending ? 'Sending is on.' : 'Sending is off.';
}

function show(view, state) {
    view.querySelector('#FinlyCount').textContent = countText(state.subscriptions);
    view.querySelector('#FinlyEnabled').checked = state.enabled;
    view.querySelector('#FinlyRelay').textContent = state.relay;
    view.querySelector('#FinlyStatus').textContent = statusText(state);
}

function url() {
    return ApiClient.getUrl('Finly/Admin');
}

function load(view) {
    Dashboard.showLoadingMsg();
    return ApiClient.getJSON(url())
        .then(function (state) {
            show(view, state);
        })
        .catch(function () {
            Dashboard.alert('Finly couldn\'t read its settings.');
        })
        .finally(function () {
            Dashboard.hideLoadingMsg();
        });
}

function save(view) {
    Dashboard.showLoadingMsg();
    var body = {
        enabled: view.querySelector('#FinlyEnabled').checked
    };

    return ApiClient.ajax({
        type: 'POST',
        url: url(),
        data: JSON.stringify(body),
        contentType: 'application/json',
        dataType: 'json'
    })
        .then(function (state) {
            show(view, state);
            Dashboard.processPluginConfigurationUpdateResult();
        })
        .catch(function () {
            Dashboard.alert('Finly couldn\'t save its settings.');
        })
        .finally(function () {
            Dashboard.hideLoadingMsg();
        });
}

export default function (view) {
    view.querySelector('#FinlyConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        save(view);
        return false;
    });

    view.addEventListener('viewshow', function () {
        load(view);
    });
}
