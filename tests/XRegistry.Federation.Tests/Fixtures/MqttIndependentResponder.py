# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Independent MQTT 5 read responder for the authenticated loopback fixture."""

import base64
import json
import os
import sys
import time
import uuid
from urllib.parse import quote, unquote, urlsplit

import paho.mqtt.client as mqtt
from paho.mqtt.packettypes import PacketTypes
from paho.mqtt.properties import Properties


def rpc(topic_base, descriptor):
    operation, target = descriptor["operation"], descriptor["target"]
    args = {k: v for k, v in descriptor.items() if k in ("flags", "body", "page")}
    if operation in ("model", "capabilities"):
        return f"{topic_base}/{operation}/read", args
    if operation in ("entity", "collection", "document"):
        args["flags"] = {"doc": True}
        return topic_base + ("/document" if operation == "document" else "") + "/read" + target, args
    if "surface" in descriptor:
        return f"{topic_base}/{descriptor['surface']}/{operation}", args
    prefix = "/document/" if descriptor.get("view") == "document" else "/"
    return topic_base + prefix + operation + target, args


def main():
    endpoint = urlsplit(os.environ["XREGISTRY_TEST_MQTT_BROKER"])
    if endpoint.scheme != "mqtts" or endpoint.hostname != "localhost":
        raise ValueError("The fixture requires an authenticated TLS loopback broker.")
    requests = "qualification/deployment/request"
    replies = "qualification/deployment/reply"
    collection = "/sets/test/things"
    version = collection + "/pump/versions/1"
    assigned = collection + "/pump/versions/server-chosen"
    assigned_location = f"mqtts://localhost:{endpoint.port}/{quote(requests)}/read{assigned}"
    model = {"groups": {"sets": {"singular": "set", "resources": {"things": {"singular": "thing"}}}}}
    capabilities = {"available": {}, "federation": {"resolution": "producer"}}
    expected = [
        ("capabilities", "/", capabilities),
        ("model", "/", model),
        ("entity", collection + "/pump", {"xid": collection + "/pump", "self": "#", "thingid": "pump"}),
        ("collection", collection, {
            "pump": {"xid": collection + "/pump", "self": "#/pump", "thingid": "pump"},
            "valve": {"xid": collection + "/valve", "self": "#/valve", "thingid": "valve"},
        }),
        ("document", version, {"metadata": {"versionid": "1", "xid": version}, "document": {
            "base64": base64.b64encode(b"\x00\xff\r\n").decode("ascii"),
            "contenttype": "application/octet-stream",
        }}),
    ]
    root = {"xid": "/", "registryid": "python-registry", "specversion": "1.0-rc4"}
    root_read = {"operation": "read", "target": "/"}
    native = [
        (root_read, {**root, "registryuri": "urn:plant:View"}),
        (root_read, root),
        (root_read, {**root, "registryuri": "urn:plant:view"}),
        (root_read, {**root, "registryuri": "relative"}),
        (root_read, None),
        ({"operation": "read", "target": "/", "surface": "model"}, model),
        ({"operation": "read", "target": "/", "surface": "capabilities"}, capabilities),
        ({"operation": "read", "target": version, "view": "document"}, {
            "metadata": {"xid": version, "versionid": "1", "thingid": "pump"},
            "document": {"base64": base64.b64encode(b"\x00\x7f\r\n").decode("ascii"),
                         "contenttype": "application/octet-stream"},
        }),
    ]
    cursor = "python+page/2=="
    first_page = {"operation": "read", "target": collection, "flags": {"doc": True}, "page": {"limit": 1}}
    next_page = {"operation": "read", "target": collection, "flags": {"doc": True}, "page": {"cursor": cursor}}

    def page(identifier, offset, links):
        return {
            "value": {identifier: {"xid": collection + "/" + identifier, "self": "#/" + identifier}},
            "order": [identifier],
            "page": {"links": [
                {"rel": "self", "cursor": cursor if offset else "python-first", "offset": offset, "limit": 1, "count": 2},
                *links,
            ]},
            "origin": origin("/sets/upstream/things"),
            "memberorigins": {identifier: member_origin(identifier)},
        }

    def origin(xid):
        return {"source": "independent-python", "selectedxid": xid, "revision": "independent-1"}

    def member_origin(identifier):
        return {"source": "supplier-" + identifier, "selectedxid": "/sets/upstream/things/" + identifier,
                "revision": identifier + "-pin", "registryuri": "urn:plant:" + identifier,
                "catalog": {"source": "catalog", "selectedxid": "/categories/public/registries/" + identifier + "/versions/v2",
                            "advertisement": {"binding": "http", "endpoint": "https://" + identifier + ".example/"}}}

    pages = [
        (first_page, page("valve", 0, [{"rel": "next", "cursor": cursor, "offset": 1, "count": 2}])),
        (next_page, page("pump", 1, [{"rel": "prev", "cursor": "python-first", "offset": 0, "count": 2}])),
    ]
    mutation_requests = [
        {"operation": "update", "target": version, "flags": {"doc": True},
         "body": {"epoch": 4, "name": "updated by MQTT"}},
        {"operation": "update", "target": version, "flags": {"doc": True},
         "body": {"epoch": 4, "name": "stale overwrite"}},
        {"operation": "read", "target": version, "flags": {"doc": True}},
        {"operation": "replace", "target": version, "view": "document", "flags": {"doc": True},
         "body": {"metadata": {"epoch": 5}, "document": {"base64": "", "contenttype": "application/octet-stream"}}},
        {"operation": "read", "target": version, "view": "document"},
        {"operation": "delete", "target": version, "flags": {"epoch": 5}},
        {"operation": "delete", "target": version, "flags": {"epoch": 6}},
        {"operation": "read", "target": version, "view": "document"},
        {"operation": "upsert", "target": collection + "/pump", "flags": {"doc": True},
         "body": {"name": "new publication"}},
        {"operation": "read", "target": assigned},
    ]
    version_metadata = {"xid": version, "versionid": "1", "self": "#", "epoch": 4, "name": "original"}
    version_document = {"base64": base64.b64encode(b"\x00\x7f\r\n").decode("ascii"),
                        "contenttype": "application/octet-stream"}
    published = set()
    client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="independent-short-reader", protocol=mqtt.MQTTv5)
    client.username_pw_set("xregreceiver", os.environ["XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"])
    client.tls_set(ca_certs=os.environ["XREGISTRY_TEST_MQTT_CA"])

    def connect(peer, _state, _flags, reason, _props):
        if reason.is_failure or peer.subscribe(requests + "/#", qos=1)[0] != mqtt.MQTT_ERR_SUCCESS:
            raise RuntimeError("Independent producer could not subscribe.")

    def subscribed(_peer, _state, _mid, reasons, _props):
        if len(reasons) != 1 or reasons[0].is_failure:
            raise RuntimeError("Broker denied independent producer subscription.")
        print("READY", flush=True)

    def receive(peer, _state, message):
        if expected:
            operation, target, value = expected.pop(0)
            expected_body = {"operation": operation, "target": target}
            result_body = {"value": value, "origin": origin(target)}
            if operation == "collection":
                result_body["memberorigins"] = {
                    "pump": member_origin("pump"),
                    "valve": member_origin("valve"),
                }
        elif native:
            expected_body, value = native.pop(0)
            result_body = {"value": value}
            if expected_body == root_read:
                result_body["origin"] = {**origin("/"), "registryuri": "urn:plant:View"}
        elif pages:
            expected_body, result_body = pages.pop(0)
        else:
            expected_body = mutation_requests.pop(0)
            result_body = None
        topic, args = rpc(requests, expected_body)
        body = expected_body
        request = message.properties
        if (message.topic != topic or json.loads(message.payload) != args or request.ResponseTopic != replies
                or request.UserProperty != [("__protVer", "1.0")]
                or request.ContentType != "application/json" or request.PayloadFormatIndicator != 1
                or len(request.CorrelationData) != 16 or request.MessageExpiryInterval < 1):
            raise RuntimeError("The request did not match the independent wire fixture.")
        props = Properties(PacketTypes.PUBLISH)
        props.CorrelationData = request.CorrelationData
        props.MessageExpiryInterval = min(5, request.MessageExpiryInterval)
        props.ContentType = "application/json"
        props.PayloadFormatIndicator = 1
        props.UserProperty = [("__protVer", "1.0"), ("__stat", "200")]
        if body == root_read and result_body["value"] is None:
            payload = {"error": {"code": "forbidden", "message": "Root access denied."}}
        elif result_body is not None:
            payload = {"result": result_body}
        elif body["operation"] == "upsert":
            version_metadata.update(xid=assigned, versionid="server-chosen", self="#",
                                    epoch=1, name=body["body"]["name"])
            payload = {"result": {"value": version_metadata, "location": assigned_location, "contentlocation": assigned_location}}
        elif body["operation"] == "delete":
            if body["flags"]["epoch"] == version_metadata["epoch"]:
                version_metadata.clear()
                version_document.clear()
                payload = {"result": {"value": None}}
            else:
                payload = {"error": {"code": "mismatched_epoch", "message": "The exact Version epoch changed."}}
        elif body["operation"] == "read":
            if version_metadata:
                if body["target"] == assigned:
                    value = {**version_metadata, "self": assigned_location}
                elif body.get("view") == "document":
                    metadata = dict(version_metadata)
                    if not body.get("flags", {}).get("doc"):
                        root = f"mqtts://localhost:{endpoint.port}/{quote(requests)}"
                        metadata.update(self=f"{root}/read{version}", documenturl=f"{root}/document/read{version}")
                    value = {"metadata": metadata, "document": version_document}
                else:
                    value = version_metadata
                payload = {"result": {"value": value}}
            else:
                payload = {"error": {"code": "not_found", "message": "The exact Version is absent."}}
        elif body["operation"] == "replace" and body["body"]["metadata"]["epoch"] == version_metadata["epoch"]:
            version_metadata["epoch"] += 1
            version_document.update(body["body"]["document"])
            payload = {"result": {"value": {"metadata": version_metadata, "document": version_document}}}
        elif body["body"]["epoch"] == version_metadata["epoch"]:
            version_metadata["epoch"] += 1
            version_metadata["name"] = body["body"]["name"]
            payload = {"result": {"value": version_metadata}}
        else:
            payload = {"error": {"code": "mismatched_epoch", "message": "The exact Version epoch changed."}}
        result = peer.publish(replies, json.dumps(payload), qos=1, properties=props)
        if result.rc != mqtt.MQTT_ERR_SUCCESS:
            raise RuntimeError("Independent producer could not publish the reply.")
        published.add(result.mid)

    def acknowledged(_peer, _state, mid, reason, _props):
        if reason.is_failure:
            raise RuntimeError("Broker rejected the independent reply.")
        published.remove(mid)

    client.on_connect = connect
    client.on_subscribe = subscribed
    client.on_message = receive
    client.on_publish = acknowledged
    client.connect("localhost", endpoint.port, keepalive=15)
    try:
        # Match the parent multi-exchange scenario budget, not the per-request deadline.
        deadline = time.monotonic() + 90
        while expected or native or pages or mutation_requests or published:
            if time.monotonic() >= deadline or client.loop(timeout=0.25) != mqtt.MQTT_ERR_SUCCESS:
                raise RuntimeError("Independent producer did not complete its replies: "
                                   f"{len(expected) + len(native) + len(pages) + len(mutation_requests)} requests "
                                   f"and {len(published)} acknowledgments remaining.")
    finally:
        client.disconnect()


def request_dotnet_view():
    endpoint = urlsplit(os.environ["XREGISTRY_TEST_MQTT_BROKER"])
    if endpoint.scheme != "mqtts" or endpoint.hostname != "localhost":
        raise ValueError("The fixture requires an authenticated TLS loopback broker.")
    requests = "qualification/deployment/request"
    replies = "qualification/deployment/reply"
    collection = "/sets/team/things"
    resource = collection + "/a"
    version = resource + "/versions/1.0.0"
    operations = [
        ("capabilities", {"operation": "capabilities", "target": "/"}),
        ("model", {"operation": "model", "target": "/"}),
        ("entity", {"operation": "entity", "target": resource}),
        ("collection", {"operation": "collection", "target": collection}),
        ("document", {"operation": "document", "target": version}),
        ("native-root", {"operation": "read", "target": "/"}),
        ("native-model", {"operation": "read", "target": "/", "surface": "model"}),
        ("native-capabilities", {"operation": "read", "target": "/", "surface": "capabilities"}),
        ("native-document", {"operation": "read", "target": version, "view": "document"}),
        ("native-page", {"operation": "read", "target": collection, "flags": {"doc": True}, "page": {"limit": 1}}),
        ("native-next", {"operation": "read", "target": collection, "flags": {"doc": True}, "page": {}}),
        ("native-update", {"operation": "update", "target": version, "flags": {"doc": True},
                           "body": {"name": "new from Python"}}),
        ("native-stale", {"operation": "update", "target": version, "flags": {"doc": True},
                          "body": {"name": "must not overwrite"}}),
        ("native-readback", {"operation": "read", "target": version, "flags": {"doc": True}}),
        ("native-empty-replace", {"operation": "replace", "target": version, "view": "document", "flags": {"doc": True},
                                 "body": {"metadata": {"wotid": "urn:test:device:v1"},
                                          "document": {"base64": "", "contenttype": "application/octet-stream"}}}),
        ("native-empty-read", {"operation": "read", "target": version, "view": "document"}),
        ("native-stale-delete", {"operation": "delete", "target": version, "flags": {}}),
        ("native-delete", {"operation": "delete", "target": version, "flags": {}}),
        ("native-missing", {"operation": "read", "target": version, "view": "document"}),
        ("native-process", {"operation": "upsert", "target": collection + "/new-pump", "view": "document",
                            "flags": {"doc": True},
                            "body": {"metadata": {"wotid": "urn:test:new-pump", "name": "created by Python"},
                                     "document": {"base64": "AP8=", "contenttype": "application/octet-stream"}}}),
        ("native-assigned", {"operation": "read"}),
        ("native-stale-collection-delete", {"operation": "delete", "target": collection,
                                          "body": {"b": {}, "new-pump": {"meta": {"epoch": 999}}}}),
        ("native-collection-unchanged", {"operation": "read", "target": collection}),
        ("native-selective-delete", {"operation": "delete", "target": collection, "body": {"b": {}}}),
        ("native-collection-pruned", {"operation": "read", "target": collection}),
    ]
    active = None
    done = False
    version_epoch = None
    replacement_epoch = None
    next_cursor = None
    assigned_target = None
    client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="independent-short-requester", protocol=mqtt.MQTTv5)
    client.username_pw_set("xregsender", os.environ["XREGISTRY_TEST_MQTT_SENDER_PASSWORD"])
    client.tls_set(ca_certs=os.environ["XREGISTRY_TEST_MQTT_CA"])
    connect_properties = Properties(PacketTypes.CONNECT)
    connect_properties.MaximumPacketSize = 64 * 1024

    def send_next(peer):
        nonlocal active, done
        if not operations:
            done = True
            return
        name, body = operations.pop(0)
        if name == "native-next":
            body["page"]["cursor"] = next_cursor
        if name in ("native-update", "native-stale"):
            body["body"]["epoch"] = version_epoch
        if name == "native-empty-replace":
            body["body"]["metadata"]["epoch"] = version_epoch + 1
        if name in ("native-delete", "native-stale-delete"):
            body["flags"]["epoch"] = replacement_epoch if name == "native-delete" else replacement_epoch - 1
        if name == "native-assigned":
            body["target"] = assigned_target
        props = Properties(PacketTypes.PUBLISH)
        props.CorrelationData = uuid.uuid4().bytes
        props.ResponseTopic = replies
        props.MessageExpiryInterval = 10
        props.ContentType = "application/json"
        props.PayloadFormatIndicator = 1
        props.UserProperty = [("__protVer", "1.0")]
        active = (name, body["target"], props.CorrelationData)
        topic, args = rpc(requests, body)
        if peer.publish(topic, json.dumps(args), qos=1,
                        properties=props).rc != mqtt.MQTT_ERR_SUCCESS:
            raise RuntimeError("Independent requester could not publish the request.")

    def connect(peer, _state, _flags, reason, _props):
        if reason.is_failure or peer.subscribe(replies, qos=1)[0] != mqtt.MQTT_ERR_SUCCESS:
            raise RuntimeError("Independent requester could not subscribe.")

    def subscribed(peer, _state, _mid, reasons, _props):
        if len(reasons) != 1 or reasons[0].is_failure:
            raise RuntimeError("Broker denied independent requester subscription.")
        send_next(peer)

    def receive(peer, _state, message):
        nonlocal version_epoch, replacement_epoch, next_cursor, assigned_target
        name, target, correlation = active
        props = message.properties
        users = dict(props.UserProperty)
        if "xregtxid" in users and not users.pop("xregtxid"):
            raise RuntimeError("Empty transaction ID")
        if (message.topic != replies or message.qos != 1 or message.retain or props.CorrelationData != correlation
                or getattr(props, "ResponseTopic", None) is not None or not 1 <= props.MessageExpiryInterval <= 10
                or props.ContentType != "application/json" or props.PayloadFormatIndicator != 1
                or users != {"__protVer": "1.0", "__stat": "200"}):
            raise RuntimeError(f"Unexpected MQTT reply properties for {name}.")
        response = json.loads(message.payload)
        if name in ("native-stale", "native-stale-delete", "native-missing", "native-stale-collection-delete"):
            code = "not_found" if name == "native-missing" else "mismatched_epoch"
            if "result" in response or response["error"]["code"] != code:
                raise RuntimeError(f"The .NET host did not report {code} for {name}.")
            send_next(peer)
            return
        if "error" in response:
            raise RuntimeError(f"The .NET host rejected {name}: {response['error']['code']}.")
        result = response["result"]
        value = result["value"]
        if name == "capabilities":
            valid = value["available"]["entities"]["mutable"] is True
        elif name == "model":
            valid = value["groups"]["sets"]["resources"]["things"]["singular"] == "thingmodel"
        elif name == "entity":
            valid = value["xid"] == resource and value["self"] == "#"
        elif name == "collection":
            valid = set(value) == {"a", "b"} and value["a"]["xid"] == resource and value["a"]["self"] == "#/a"
        elif name == "document":
            valid = (value["document"]["contenttype"] == "application/octet-stream"
                     and base64.b64decode(value["document"]["base64"], validate=True) == b"\x00\x7f\r\n")
        elif name == "native-root":
            valid = value["xid"] == "/" and value["registryid"] == "live"
        elif name == "native-model":
            valid = value["groups"]["sets"]["resources"]["things"]["singular"] == "thingmodel"
        elif name == "native-capabilities":
            valid = value["available"]["entities"]["mutable"] is True
        elif name == "native-document":
            document = value["document"]
            valid = (value["metadata"]["xid"] == version and value["metadata"]["versionid"] == "1.0.0"
                     and document["contenttype"] == "application/octet-stream"
                     and base64.b64decode(document["base64"], validate=True) == b"\x00\x7f\r\n")
            version_epoch = value["metadata"]["epoch"]
        elif name in ("native-page", "native-next"):
            links = {link["rel"]: link for link in result["page"]["links"]}
            member = "a" if name == "native-page" else "b"
            offset = 0 if member == "a" else 1
            valid = (result["order"] == [member] and list(value) == [member]
                     and value[member]["xid"] == collection + "/" + member
                     and links["self"]["offset"] == offset and links["self"]["count"] == 2)
            if name == "native-page":
                next_cursor = links["next"]["cursor"]
                valid = valid and bool(next_cursor)
            else:
                valid = valid and "next" not in links
        elif name in ("native-empty-replace", "native-empty-read"):
            document = value["document"]
            metadata = value["metadata"]
            valid = (metadata["xid"] == version and metadata["epoch"] == version_epoch + 2
                     and document["base64"] == "" and document["contenttype"] == "application/octet-stream")
            if name == "native-empty-replace":
                replacement_epoch = metadata["epoch"]
        elif name in ("native-delete", "native-selective-delete"):
            valid = value is None
        elif name == "native-process":
            location = urlsplit(result["contentlocation"])
            topic, path = location.path[1:].split("/read/", 1)
            assigned_target = "/" + unquote(path)
            metadata = value["metadata"]
            valid = (location.scheme == "mqtts" and location.netloc == endpoint.netloc
                     and not location.query and not location.fragment and unquote(topic) == requests
                     and assigned_target == metadata["xid"] == collection + "/new-pump/versions/" + metadata["versionid"]
                     and result["location"] == result["contentlocation"] and metadata["self"] == "#"
                     and base64.b64decode(value["document"]["base64"], validate=True) == b"\x00\xff")
        elif name == "native-assigned":
            valid = value["xid"] == assigned_target and value["name"] == "created by Python"
        elif name in ("native-collection-unchanged", "native-collection-pruned"):
            members = {"b", "new-pump"} if name == "native-collection-unchanged" else {"new-pump"}
            valid = (set(value) == members and value["new-pump"]["name"] == "created by Python"
                     and all(value[key]["xid"] == collection + "/" + key for key in members))
        else:
            valid = (value["xid"] == version and value["epoch"] == version_epoch + 1
                     and value["name"] == "new from Python")
        if not valid:
            raise RuntimeError(f"Incorrect captured value for {name}.")
        send_next(peer)

    client.on_connect = connect
    client.on_subscribe = subscribed
    client.on_message = receive
    client.connect("localhost", endpoint.port, keepalive=15, properties=connect_properties)
    try:
        deadline = time.monotonic() + 20
        while not done:
            if time.monotonic() >= deadline or client.loop(timeout=0.25) != mqtt.MQTT_ERR_SUCCESS:
                raise RuntimeError("Independent requester did not complete its reads.")
        print("VERIFIED 25", flush=True)
    finally:
        client.disconnect()


def subscribe_to_endpoint(port, topic_filter):
    client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="endpoint-filter", protocol=mqtt.MQTTv5)
    subscribed = False

    def connect(peer, userdata, flags, reason, properties):
        if reason.is_failure or peer.subscribe(topic_filter, qos=1)[0] != mqtt.MQTT_ERR_SUCCESS:
            raise RuntimeError("Endpoint subscription failed.")

    def acknowledge(peer, userdata, mid, reasons, properties):
        nonlocal subscribed
        subscribed = len(reasons) == 1 and reasons[0].value == 1

    client.on_connect = connect
    client.on_subscribe = acknowledge
    client.connect("127.0.0.1", port, keepalive=15)
    try:
        deadline = time.monotonic() + 10
        while not subscribed:
            if time.monotonic() >= deadline or client.loop(timeout=0.25) != mqtt.MQTT_ERR_SUCCESS:
                raise RuntimeError("The endpoint subscription was not acknowledged.")
    finally:
        client.disconnect()


if __name__ == "__main__":
    if sys.argv[1:2] == ["subscribe"]:
        subscribe_to_endpoint(int(sys.argv[2]), sys.argv[3])
    elif sys.argv[1:] == ["request"]:
        request_dotnet_view()
    else:
        main()
